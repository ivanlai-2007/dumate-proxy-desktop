import { execFile } from "node:child_process";
import { readFileSync, writeFileSync } from "node:fs";
import { homedir, tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { readHistory } from "./requests.mjs";

const flags = process.argv.slice(2);
const sample = flags.includes("--demo");
const outputFlag = flags.indexOf("--output");
const languageFlag = flags.indexOf("--language");
if (outputFlag >= 0 && !flags[outputFlag + 1]) throw Error("--output requires a file path.");
const lang = ["en", "zh-Hans", "zh-Hant"].includes(flags[languageFlag + 1]) && languageFlag >= 0
  ? flags[languageFlag + 1] : "zh-Hant";
const localData = process.platform === "darwin"
  ? join(homedir(), "Library", "Application Support", "DuMate Proxy Desktop")
  : join(process.env.LOCALAPPDATA || join(homedir(), "AppData", "Local"), "DuMate Proxy");

function demo() {
  const models = ["deepseek-v41-flash", "glm-5", "kimi-k3", "model-text"];
  return models.flatMap((model, index) => Array.from({ length: (index + 2) * 9 }, (_, i) => {
    const streaming = i % 3 !== 0;
    const input = 1000 + index * 750 + i * 26;
    const output = 150 + i * 8 + index * 14;
    const outcome = i === 6 && index === 2 ? "client_cancelled" : i === 8 && index % 2 ? "upstream_timeout" : "ok";
    return {
      id: "demo-" + index + "-" + i, at: new Date(Date.now() - (i+index) * 1250000).toISOString(),
      model, streaming, status: outcome==="ok"?200:outcome==="upstream_timeout"?504:null,
      outcome, durationMs: outcome==="upstream_timeout"?30000:460+index*310+i*35,
      firstOutputMs: streaming&&outcome==="ok"?240+index*120+i*14:null,
      usage: i % (index+3) === 0 || outcome !== "ok" ? null : {
        input, output, cached: i%5?Math.round(input*(.38+index*.13)):null,
        reasoning: i%4?Math.round(output*.22):null,
      },
    };
  }));
}

const html = readFileSync(new URL("./dashboard.html", import.meta.url), "utf8");
const records = sample ? demo() : readHistory(join(localData,"usage-history.json"));
const data = JSON.stringify({ demo: sample, lang, records }).replaceAll("<", "\\u003c");
const output = outputFlag >= 0 ? resolve(flags[outputFlag + 1])
  : join(tmpdir(),"DuMate-models-"+new Date().toISOString().replace(/[:.]/g,"-")+".html");
writeFileSync(output, html.replace("__DUMATE_REPORT_DATA__", () => data), { flag: "wx", mode: 0o600 });
console.log(output);
if (outputFlag < 0 && process.platform === "darwin") execFile("/usr/bin/open", [output]);
