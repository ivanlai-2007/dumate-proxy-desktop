import { execFile } from "node:child_process";
import { randomBytes } from "node:crypto";
import { once } from "node:events";
import {
  existsSync, mkdirSync, readFileSync, readdirSync, writeFileSync,
} from "node:fs";
import { Agent, request as httpRequest } from "node:http";
import { createConnection } from "node:net";
import { homedir } from "node:os";
import { join } from "node:path";
import { createInterface } from "node:readline";
import { Readable } from "node:stream";
import { setTimeout as delay } from "node:timers/promises";
import { importCatalog } from "./app/src/catalog.mjs";
import { loadConfig } from "./app/src/config.mjs";
import { GatewayError, normalizeReasoningBody } from "./app/src/gateway.mjs";
import { desktopUserDataDir } from "./app/src/paths.mjs";
import { _internal } from "./app/src/server.mjs";
import { createHistory, createRequestLifecycle, markModel, observeChatResponse } from "./analytics/requests.mjs";

const desktopDir = desktopUserDataDir();
const providerRoot = join(desktopDir, "qianfan_desk_xdg");
const localData = process.platform === "darwin"
  ? join(homedir(), "Library", "Application Support", "DuMate Proxy Desktop")
  : join(process.env.LOCALAPPDATA || join(homedir(), "AppData", "Local"), "DuMate Proxy");
const keyPath = join(localData, "api-key.txt");
const safeAccount = /^[A-Za-z0-9_-]{1,160}$/;
const catalogPath = account => join(providerRoot, account, "config", "opencode", "opencode.json");
const desktopAgent = new Agent({ keepAlive: true });

class StartupError extends Error {
  constructor(code, message) {
    super(message);
    this.code = code;
  }
}

const lifetime = new AbortController();
const signal = lifetime.signal;
const consoleMode = process.argv.includes("--console");
const managedKey = !consoleMode && process.argv.includes("--managed-key");
if (consoleMode) {
  process.once("SIGINT", () => lifetime.abort());
  process.once("SIGTERM", () => lifetime.abort());
} else {
  process.stdin.once("end", () => lifetime.abort());
  process.stdin.once("error", () => lifetime.abort());
  process.stdin.resume();
}

function status(type, details = {}) {
  if (consoleMode && (type.startsWith("usage-") || type === "request-summary")) return;
  if (!consoleMode) {
    console.log(JSON.stringify({ type, ...details }));
    return;
  }

  if (type === "ready") {
    console.log("DuMate Proxy 已啟動。");
    console.log("Base URL  http://127.0.0.1:" + details.port + "/v1");
    console.log("API Key   " + keyPath);
    console.log("預設模型  " + (details.model ?? "由客戶端選擇"));
    if (details.catalogSource === "builtin") console.log("桌面版的模型資料不完整，暫用內建清單。");
    console.log("模型分析  node analytics/report.mjs");
    console.log("按 Control-C 停止代理。");
  } else if (type === "desktop-connection") {
    console.log(details.connected ? "DuMate 連線已恢復。" : "DuMate 未連線，請確認桌面版仍開啟並登入。");
  } else if (type === "error") {
    console.error(details.message + " [" + details.code + "]");
  } else {
    console.log(details.message);
  }
}

function startupFailed(code, message) {
  status("error", { code, message });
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
  let account;
  try {
    account = activeProfile();
  } catch {
    throw new StartupError("DESKTOP_LOGIN", "讀不到 DuMate 的登入狀態。請先在 DuMate 登入自己的帳號。");
  }

  let raw;
  try {
    const path = findDesktopCatalog(account);
    if (path) raw = readJson(path);
  } catch {
    throw new StartupError("DESKTOP_CONFIG", "讀不到 DuMate 的桌面模型設定。請在 DuMate 先完成一次對話，再啟動代理。");
  }
  if (!raw) {
    throw new StartupError("DESKTOP_CONFIG", "找不到目前帳號的桌面模型設定。請在 DuMate 先完成一次對話，再啟動代理。");
  }

  const options = raw.provider?.QianfanPersonalQuota?.options;
  let url;
  try { url = new URL(options?.baseURL); } catch { /* checked below */ }
  const apiKey = options?.apiKey;
  const loopback = { "127.0.0.1": "127.0.0.1", "localhost": "127.0.0.1", "[::1]": "::1" };
  if (!url || url.protocol !== "http:" || !Object.hasOwn(loopback, url.hostname) || !url.port ||
      Number(url.port) === 8787 || url.pathname.replace(/\/$/, "") !== "/api/qianfanproxy/v1" ||
      url.search || url.hash || url.username || url.password ||
      typeof apiKey !== "string" || !/^[\x21-\x7E]+$/.test(apiKey)) {
    throw new StartupError("DESKTOP_GATEWAY", "這個 DuMate 版本的模型閘道格式不相容。請先確認桌面版能直接對話。");
  }
  return { host: loopback[url.hostname], port: Number(url.port), apiKey, raw, profileId: account.profile.profileId };
}

function desktopIsListening({ host, port }) {
  return new Promise(resolve => {
    const socket = createConnection({ host, port });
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
  const desktop = readDesktopGateway();
  if (!await desktopIsListening(desktop)) {
    throw new StartupError("DESKTOP_OFFLINE", "DuMate 的本機閘道沒有回應。請保持 DuMate 開啟、確認能直接對話，再啟動代理。");
  }
  return desktop;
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
  try {
    return await existingDesktop();
  } catch (error) {
    if (!(error instanceof StartupError)) throw error;
  }
  await openDuMate();
  signal.throwIfAborted();
  let lastError;
  let shownCode;
  const deadline = Date.now() + 45000;
  while (Date.now() < deadline) {
    try {
      return await existingDesktop();
    } catch (error) {
      if (!(error instanceof StartupError)) throw error;
      lastError = error;
      if (shownCode !== error.code) {
        shownCode = error.code;
        status("waiting", { code: error.code, message: error.message });
      }
    }
    await delay(800, undefined, { signal });
  }
  throw lastError;
}

function readModelCatalog(raw) {
  try {
    return importCatalog(raw, { source: "desktop", env: {} });
  } catch {
    try {
      const builtin = readJson(new URL("./app/src/models.default.json", import.meta.url));
      return importCatalog(builtin, { source: "builtin", env: {} });
    } catch {
      throw new StartupError("MODEL_CATALOG", "桌面模型資料不完整，內建清單也無法讀取。請重新完整解壓安裝包。");
    }
  }
}

async function localProxyKey() {
  try {
    mkdirSync(localData, { recursive: true, mode: 0o700 });
    if (!existsSync(keyPath)) {
      try {
        // Exclusive creation preserves a key written by another launcher and requires no hard-link support.
        writeFileSync(keyPath, randomBytes(32).toString("hex") + "\n", { mode: 0o600, flag: "wx" });
      } catch (error) {
        if (error.code !== "EEXIST") throw error;
      }
    }
    for (let attempt = 0; attempt < 4; attempt++) {
      const key = readFileSync(keyPath, "utf8").trim();
      if (/^[a-f0-9]{64}$/.test(key)) return key;
      if (key) break;
      await delay(70, undefined, { signal });
    }
  } catch (error) {
    if (signal.aborted) throw error;
    const suffix = ["EACCES", "EPERM", "ENOTDIR", "EISDIR", "ENOSPC", "EEXIST"].includes(error.code)
      ? "_" + error.code : "";
    throw new StartupError("KEY_STORAGE" + suffix,
      "無法在個人資料夾建立或讀取 API Key。請確認資料夾可寫入，或將下方診斷代碼提供給維護者。");
  }
  throw new StartupError("KEY_FORMAT", "api-key.txt 格式有誤。請先備份舊檔，再重新啟動，以產生新金鑰。");
}

function requestDesktop(desktop, body, signal, context) {
  return new Promise((resolve, reject) => {
    // Use a dedicated loopback connection even when a system HTTP proxy is configured.
    const request = httpRequest({
      agent: desktopAgent,
      hostname: desktop.host,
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
      if (context) context.upstreamHttp = status;
      if (status < 200 || status >= 300 || status === 204 || status === 205) {
        incoming.destroy();
        reject(new GatewayError({
          status: status >= 400 && status < 600 ? status : 502,
          code: status === 401 || status === 403 ? "upstream_auth" :
            status === 429 ? "upstream_rate_limited" : "upstream_http_error",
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

function createDesktopGateway(profileId, config, lifecycle) {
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
    if (!await desktopIsListening(desktop)) throw new Error("desktop gateway disconnected");
  }

  async function chat(body, { signal } = {}) {
    const context = lifecycle.current();
    markModel(context, body);
    const deadline = signal ?? AbortSignal.timeout(config.requestTimeoutMs);
    if (context) context.deadline = deadline;
    const upstreamSignal = context ? AbortSignal.any([context.controller.signal, deadline]) : deadline;
    try {
      upstreamSignal.throwIfAborted();
      const desktop = activeGateway();
      const raw = normalizeReasoningBody(typeof body === "string" ? body : JSON.stringify(body));
      const response = await requestDesktop(desktop, raw, upstreamSignal, context);
      return observeChatResponse(response, context);
    } catch (error) {
      let failure = error;
      if (context?.controller.signal.aborted) {
        failure = new GatewayError({ status: 499, code: "client_cancelled", message: "Client disconnected." });
      } else if (deadline.aborted && deadline.reason?.name === "TimeoutError") {
        failure = new GatewayError({ status: 504, code: "upstream_timeout", message: "DuMate desktop gateway timed out." });
      } else if (!(error instanceof GatewayError)) {
        failure = new GatewayError({
          status: 502, code: "desktop_gateway_unreachable",
          message: "Could not reach the DuMate desktop gateway.",
        });
      }
      if (context && !context.finalized) context.error = failure.code;
      throw failure;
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

async function readManagedKey() {
  const reader = createInterface({ input: process.stdin, terminal: false });
  try {
    const [line] = await once(reader, "line", {
      signal: AbortSignal.any([signal, AbortSignal.timeout(5000)]),
    });
    const key = line.trim();
    if (/^[a-f0-9]{64}$/.test(key)) return key;
  } catch (error) {
    if (signal.aborted) throw error;
  } finally {
    reader.close();
    if (!signal.aborted) process.stdin.resume();
  }
  throw new StartupError("GUI_KEY_PIPE", "圖形面板未能提供 API Key。請完整解壓新版 ZIP 再啟動。");
}

async function main() {
  const suppliedKey = managedKey ? await readManagedKey() : undefined;
  const desktop = await waitForDesktop();
  signal.throwIfAborted();
  const catalog = readModelCatalog(desktop.raw);
  const config = loadConfig({
    DUMATE_HOST: "127.0.0.1",
    DUMATE_PORT: "8787",
    DUMATE_PROXY_API_KEY: suppliedKey ?? await localProxyKey(),
    DUMATE_STATE_DIR: localData,
    DUMATE_TIMEOUT_MS: process.env.DUMATE_TIMEOUT_MS,
    DUMATE_LOG_LEVEL: "silent",
  });
  const history = createHistory(join(localData, "usage-history.json"), {
    onRecord: record => status("request-summary", { record }),
    onStorageError: () => status("usage-memory"),
  });
  const lifecycle = createRequestLifecycle(history);
  const gateway = createDesktopGateway(desktop.profileId, config, lifecycle);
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
    lifecycle.handle(request, reply, path === "/v1/chat/completions", () => handleRequest(request, reply));
  });

  let healthTimer;
  signal.addEventListener("abort", () => {
    clearInterval(healthTimer);
    desktopAgent.destroy();
    server.close(() => history.flush().finally(() => process.exit(0)));
    server.closeAllConnections();
    setTimeout(() => process.exit(0), 1200).unref();
  }, { once: true });

  server.on("error", error => {
    if (error.code === "EADDRINUSE") {
      startupFailed("PORT_IN_USE", "本機 8787 端口已被使用。請關閉其他使用此端口的服務後，再啟動代理。");
    } else if (error.code === "EACCES") {
      startupFailed("PORT_DENIED", "系統拒絕監聽本機 8787 端口。即使沒有服務監聽，這個端口也可能被系統保留。");
    } else {
      startupFailed("PORT_BIND", "無法監聽本機 8787 端口。請提供下方的診斷代碼。");
    }
  });
  server.listen(config.port, config.host, () => {
    if (signal.aborted) return;
    status("usage-history", { records: history.snapshot() });
    status("ready", { model: catalog.defaultChatModel, port: config.port, catalogSource: catalog.source });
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
    if (error instanceof StartupError) startupFailed(error.code, error.message);
    else startupFailed("PROXY_START", "代理在初始化時發生錯誤。請將下方的診斷代碼與版本提供給維護者。");
  }
}
