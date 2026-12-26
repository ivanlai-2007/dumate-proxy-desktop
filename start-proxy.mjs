import { execFile } from "node:child_process";
import { randomBytes } from "node:crypto";
import {
  existsSync, linkSync, mkdirSync, readFileSync, readdirSync, unlinkSync, writeFileSync,
} from "node:fs";
import { Agent, request as httpRequest } from "node:http";
import { createConnection } from "node:net";
import { homedir } from "node:os";
import { join } from "node:path";
import { Readable } from "node:stream";
import { setTimeout as delay } from "node:timers/promises";
import { importCatalog } from "./app/src/catalog.mjs";
import { loadConfig } from "./app/src/config.mjs";
import { GatewayError, normalizeReasoningBody } from "./app/src/gateway.mjs";
import { desktopUserDataDir } from "./app/src/paths.mjs";
import { _internal } from "./app/src/server.mjs";

const desktopDir = desktopUserDataDir();
const providerRoot = join(desktopDir, "qianfan_desk_xdg");
const localData = process.platform === "darwin"
  ? join(homedir(), "Library", "Application Support", "DuMate Proxy Desktop")
  : join(process.env.LOCALAPPDATA || join(homedir(), "AppData", "Local"), "DuMate Proxy");
const keyPath = join(localData, "api-key.txt");
const safeAccount = /^[A-Za-z0-9_-]{1,160}$/;
const catalogPath = account => join(providerRoot, account, "config", "opencode", "opencode.json");
const desktopAgent = new Agent({ keepAlive: true });

class StartupError extends Error {}

const lifetime = new AbortController();
const signal = lifetime.signal;
const consoleMode = process.argv.includes("--console");
if (consoleMode) {
  process.once("SIGINT", () => lifetime.abort());
  process.once("SIGTERM", () => lifetime.abort());
} else {
  process.stdin.once("end", () => lifetime.abort());
  process.stdin.once("error", () => lifetime.abort());
  process.stdin.resume();
}

function status(type, details = {}) {
  if (!consoleMode) {
    console.log(JSON.stringify({ type, ...details }));
    return;
  }

  if (type === "ready") {
    console.log("DuMate Proxy 已啟動。");
    console.log("Base URL  http://127.0.0.1:" + details.port + "/v1");
    console.log("API Key   " + keyPath);
    console.log("預設模型  " + (details.model ?? "由客戶端選擇"));
    console.log("按 Control-C 停止代理。");
  } else if (type === "desktop-connection") {
    console.log(details.connected ? "DuMate 連線已恢復。" : "DuMate 未連線，請確認桌面版仍開啟並登入。");
  } else if (type === "error") {
    console.error(details.message);
  } else {
    console.log(details.message);
  }
}

function startupFailed(message) {
  status("error", { message });
  process.exitCode = 1;
  process.stdin.destroy();
}

function readJson(path) {
  return JSON.parse(readFileSync(path, "utf8").replace(/^\uFEFF/, ""));
}

function activeProfile() {
  const { activeProfileId, accountProfiles } = readJson(join(desktopDir, "auth.json"));
  const profile = accountProfiles?.find(item => item.profileId === activeProfileId);
  if (!activeProfileId || !profile) throw new Error("active profile missing");
  return { profile, profileCount: accountProfiles.length };
}

function findDesktopCatalog({ profile, profileCount }) {
  const matches = [...new Set([profile.bceAccountId, profile.profileId])]
    .filter(value => typeof value === "string" && value !== "global" && safeAccount.test(value))
    .map(catalogPath)
    .filter(existsSync);
  if (matches.length === 1) return matches[0];
  if (matches.length || profileCount !== 1) return undefined;

  const candidates = readdirSync(providerRoot, { withFileTypes: true })
    .filter(entry => entry.isDirectory() && entry.name !== "global" && safeAccount.test(entry.name))
    .map(entry => catalogPath(entry.name))
    .filter(existsSync);
  if (candidates.length === 1) return candidates[0];
}

function readDesktopGateway() {
  const account = activeProfile();
  const path = findDesktopCatalog(account);
  if (!path) throw new Error("desktop catalog unavailable");
  const raw = readJson(path);
  const { baseURL, apiKey } = raw.provider.QianfanPersonalQuota.options;
  const url = new URL(baseURL);
  if (url.protocol !== "http:" || url.hostname !== "127.0.0.1" || !url.port ||
      Number(url.port) === 8787 || url.pathname.replace(/\/$/, "") !== "/api/qianfanproxy/v1" ||
      url.search || url.hash || url.username || url.password ||
      typeof apiKey !== "string" || !/^[\x21-\x7E]+$/.test(apiKey)) {
    throw new Error("unsupported desktop gateway");
  }
  return { port: Number(url.port), apiKey, raw, profileId: account.profile.profileId };
}

function desktopIsListening(port) {
  return new Promise(resolve => {
    const socket = createConnection({ host: "127.0.0.1", port });
    const finish = ready => {
      socket.destroy();
      resolve(ready);
    };
    socket.once("connect", () => finish(true));
    socket.once("error", () => finish(false));
    socket.setTimeout(700, () => finish(false));
  });
}

async function existingDesktop() {
  try {
    const desktop = readDesktopGateway();
    if (await desktopIsListening(desktop.port)) return desktop;
  } catch {
    // During desktop startup, its login and model files may still be missing.
  }
}

function openDuMate() {
  if (process.platform === "darwin") {
    return new Promise(resolve => {
      execFile("/usr/bin/open", ["-g", "-j", "-a", "DuMate"], { signal, timeout: 6000 },
        error => resolve(!error));
    });
  }
  if (process.platform !== "win32") return Promise.resolve(false);
  const windows = process.env.SystemRoot || "C:\\Windows";
  const powershell = join(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
  const command = [
    "$names = @('DuMate', '百度搭子', '百度搭子 DuMate', 'DuMate 百度搭子')",
    "$roots = @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('CommonPrograms')) | Where-Object { $_ }",
    "$link = Get-ChildItem -LiteralPath $roots -Filter '*.lnk' -Recurse -ErrorAction SilentlyContinue | Where-Object { $names -contains $_.BaseName } | Select-Object -First 1",
    "if ($link) { Start-Process -FilePath $link.FullName -ErrorAction Stop; exit 0 }",
    "$app = Get-StartApps -ErrorAction SilentlyContinue | Where-Object { $names -contains $_.Name } | Select-Object -First 1",
    "if ($app) { Start-Process -FilePath (Join-Path $env:SystemRoot 'explorer.exe') -ArgumentList ('shell:AppsFolder\\' + $app.AppID) -ErrorAction Stop; exit 0 }",
    "exit 1",
  ].join("\n");
  return new Promise(resolve => {
    execFile(powershell, ["-NoProfile", "-NonInteractive", "-Command", command], {
      windowsHide: true,
      timeout: 6000,
      signal,
    }, error => resolve(!error));
  });
}

async function waitForDesktop() {
  const current = await existingDesktop();
  if (current) return current;
  if (await openDuMate()) {
    status("waiting", { message: "請等候 DuMate 啟動。如果出現登入畫面，請登入校園帳號。" });
  } else {
    status("waiting", { message: "請開啟 DuMate 並登入自己的校園帳號，這個視窗會等候連線。" });
  }
  const deadline = Date.now() + 45000;
  while (Date.now() < deadline) {
    const desktop = await existingDesktop();
    if (desktop) return desktop;
    await delay(800, undefined, { signal });
  }
  throw new StartupError("找不到 DuMate 的本機模型閘道。請在 DuMate 登入校園帳號、確認可正常對話後，再雙擊啟動。");
}

function localProxyKey() {
  mkdirSync(localData, { recursive: true, mode: 0o700 });
  if (!existsSync(keyPath)) {
    const temporary = join(localData, ".new-key-" + randomBytes(12).toString("hex"));
    writeFileSync(temporary, randomBytes(32).toString("hex") + "\n", { mode: 0o600, flag: "wx" });
    try {
      linkSync(temporary, keyPath);
    } catch (error) {
      if (error.code !== "EEXIST") throw error;
    } finally {
      unlinkSync(temporary);
    }
  }
  const key = readFileSync(keyPath, "utf8").trim();
  if (!/^[a-f0-9]{64}$/.test(key)) {
    throw new StartupError("api-key.txt 格式有誤。請移走舊檔後重新啟動，讓程式產生新金鑰。");
  }
  return key;
}

function requestDesktop(desktop, body, signal) {
  return new Promise((resolve, reject) => {
    // Use a dedicated loopback connection even when a system HTTP proxy is configured.
    const request = httpRequest({
      agent: desktopAgent,
      hostname: "127.0.0.1",
      port: desktop.port,
      path: "/api/qianfanproxy/v1/chat/completions",
      method: "POST",
      headers: {
        Authorization: "Bearer " + desktop.apiKey,
        "Content-Type": "application/json",
        "Content-Length": Buffer.byteLength(body),
        "Accept-Encoding": "identity",
        Accept: "application/json, text/event-stream",
      },
      signal,
    }, incoming => {
      const status = incoming.statusCode;
      if (status < 200 || status >= 300 || status === 204 || status === 205) {
        incoming.destroy();
        reject(new GatewayError({
          status: status >= 400 && status < 600 ? status : 502,
          code: "desktop_gateway_error",
          message: "The DuMate desktop gateway returned HTTP " + status + ".",
        }));
        return;
      }
      const headers = new Headers();
      for (const name of ["content-type", "x-request-id"]) {
        if (typeof incoming.headers[name] === "string") headers.set(name, incoming.headers[name]);
      }
      resolve(new Response(Readable.toWeb(incoming), { status, headers }));
    });
    request.on("error", reject);
    request.end(body);
  });
}

function createDesktopGateway(profileId, config) {
  function activeGateway() {
    try {
      const desktop = readDesktopGateway();
      if (desktop.profileId === profileId) return desktop;
    } catch {
      // The session may have signed out or switched accounts.
    }
    throw new GatewayError({
      status: 503,
      code: "desktop_profile_unavailable",
      message: "Open DuMate and sign in to the same account, then restart the proxy if the account changed.",
    });
  }

  async function checkConnection() {
    const desktop = activeGateway();
    if (!await desktopIsListening(desktop.port)) throw new Error("desktop gateway disconnected");
  }

  async function chat(body, { signal } = {}) {
    const desktop = activeGateway();
    const raw = normalizeReasoningBody(typeof body === "string" ? body : JSON.stringify(body));
    try {
      return await requestDesktop(desktop, raw, signal ?? AbortSignal.timeout(config.requestTimeoutMs));
    } catch (error) {
      if (error instanceof GatewayError) throw error;
      throw new GatewayError({
        status: 502,
        code: "desktop_gateway_unreachable",
        message: "Could not reach the DuMate desktop gateway.",
      });
    }
  }

  async function chatJson(body, options) {
    const response = await chat(body, options);
    try {
      return await response.json();
    } catch {
      throw new GatewayError({ status: 502, message: "The desktop gateway returned invalid JSON." });
    }
  }

  return { checkConnection, chat, chatJson };
}

async function main() {
  const desktop = await waitForDesktop();
  signal.throwIfAborted();
  const catalog = importCatalog(desktop.raw, { source: "desktop", env: {} });
  const config = loadConfig({
    DUMATE_HOST: "127.0.0.1",
    DUMATE_PORT: "8787",
    DUMATE_PROXY_API_KEY: localProxyKey(),
    DUMATE_STATE_DIR: localData,
    DUMATE_LOG_LEVEL: "silent",
  });
  const gateway = createDesktopGateway(desktop.profileId, config);
  const auth = { cookieHeader: gateway.checkConnection };
  const server = _internal.createProxyServer({ config, auth, gateway, catalog });
  const [handleRequest] = server.listeners("request");
  const routes = new Map([
    ["/healthz", "GET"],
    ["/v1/models", "GET"],
    ["/v1/chat/completions", "POST"],
    ["/v1/images/generations", "POST"],
    ["/v1/images/edits", "POST"],
  ]);
  server.off("request", handleRequest);
  server.on("request", (request, reply) => {
    const path = (request.url || "").split("?", 1)[0].replace(/\/+$/, "");
    if (routes.get(path) !== request.method) {
      _internal.sendJson(reply, 404, { error: { type: "invalid_request_error", message: "Unknown route." } });
      return;
    }
    handleRequest(request, reply);
  });

  let healthTimer;
  signal.addEventListener("abort", () => {
    clearInterval(healthTimer);
    desktopAgent.destroy();
    server.close(() => process.exit(0));
    server.closeAllConnections();
    setTimeout(() => process.exit(0), 1200).unref();
  }, { once: true });

  server.on("error", error => {
    startupFailed(error.code === "EADDRINUSE"
      ? "本機 8787 端口已被使用。請先關閉其他使用此端口的代理，再按啟動。"
      : "無法監聽本機 8787 端口。");
  });
  server.listen(config.port, config.host, () => {
    if (signal.aborted) return;
    status("ready", { model: catalog.defaultChatModel, port: config.port });
    let connected = true;
    healthTimer = setInterval(async () => {
      let ready = false;
      try {
        await gateway.checkConnection();
        ready = true;
      } catch {
        // The desktop application is closed or the account has changed.
      }
      if (!signal.aborted && ready !== connected) {
        connected = ready;
        status("desktop-connection", { connected });
      }
    }, 3000);
  });
}

try {
  await main();
} catch (error) {
  if (signal.aborted) {
    process.stdin.destroy();
  } else {
    startupFailed(error instanceof StartupError
      ? error.message
      : "無法啟動代理。請確認 DuMate 已登入，且目前的使用者帳號可寫入本機資料夾。");
  }
}
