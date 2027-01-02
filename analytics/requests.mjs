import { AsyncLocalStorage } from "node:async_hooks";
import { randomUUID } from "node:crypto";
import { readFileSync, statSync } from "node:fs";
import { mkdir, rename, writeFile, unlink } from "node:fs/promises";
import { dirname } from "node:path";

export const historyLimit = 500;
const snapshotBytes = 1024 * 1024;
const responseBytes = 2 * 1024 * 1024;
const modelPattern = /^[A-Za-z0-9][A-Za-z0-9._/-]{0,159}$/;
const nonnegative = value => Number.isSafeInteger(value) && value >= 0 ? value : null;

export function readHistory(file) {
  try {
    if (statSync(file).size > snapshotBytes) return [];
    const rows = JSON.parse(readFileSync(file, "utf8"));
    if (!Array.isArray(rows)) return [];
    return rows.filter(row => typeof row?.id === "string" && /^[a-f0-9-]{36}$/.test(row.id) &&
      modelPattern.test(row?.model ?? "") && typeof row.at === "string" && Number.isFinite(Date.parse(row.at))
    ).slice(-historyLimit).map(row => ({
      id: row.id, at: new Date(row.at).toISOString(), model: row.model, streaming: row.streaming === true,
      status: nonnegative(row.status), upstreamHttp: nonnegative(row.upstreamHttp),
      outcome: typeof row.outcome === "string" && /^[a-z_]{1,64}$/.test(row.outcome) ? row.outcome : "unknown",
      durationMs: nonnegative(row.durationMs), firstOutputMs: nonnegative(row.firstOutputMs),
      doneMarker: typeof row.doneMarker === "boolean" ? row.doneMarker : null,
      usage: row.usage && Object.fromEntries(["input", "output", "total", "cached", "reasoning"]
        .map(key => [key, nonnegative(row.usage[key])])),
    }));
  } catch {
    return [];
  }
}

export function createHistory(file, { onRecord = () => {}, onStorageError = () => {} } = {}) {
  const rows = readHistory(file);
  let timer;
  let writes = Promise.resolve();
  let dirty = false;
  let storageAvailable = true;
  const temp = file + "." + randomUUID() + ".tmp";

  function flush() {
    clearTimeout(timer);
    timer = undefined;
    if (!dirty || !storageAvailable) return writes;
    dirty = false;
    const data = JSON.stringify(rows);
    writes = writes.then(async () => {
      if (!storageAvailable) return;
      try {
        await mkdir(dirname(file), { recursive: true, mode: 0o700 });
        await writeFile(temp, data, { mode: 0o600, flag: "wx" });
        await rename(temp, file);
      } catch {
        storageAvailable = false;
        await unlink(temp).catch(() => {});
        onStorageError();
      }
    });
    return writes;
  }

  function add(row) {
    rows.push(row);
    if (rows.length > historyLimit) rows.shift();
    dirty = true;
    if (!timer && storageAvailable) {
      timer = setTimeout(flush, 700);
      timer.unref();
    }
    onRecord(row);
  }

  return { add, flush, snapshot: () => rows.slice() };
}

export function normalizeUsage(usage) {
  if (!usage || typeof usage !== "object") return null;
  // Cached input and reasoning are subsets, never counted twice.
  const input = nonnegative(usage.prompt_tokens ?? usage.input_tokens);
  const output = nonnegative(usage.completion_tokens ?? usage.output_tokens);
  const cached = nonnegative(usage.prompt_tokens_details?.cached_tokens ??
    usage.input_tokens_details?.cached_tokens ?? usage.prompt_cache_hit_tokens);
  const reasoning = nonnegative(usage.completion_tokens_details?.reasoning_tokens ??
    usage.output_tokens_details?.reasoning_tokens);
  const total = nonnegative(usage.total_tokens) ?? (input != null && output != null ? nonnegative(input + output) : null);
  if ([input, output, total, cached, reasoning].every(value => value == null)) return null;
  return {
    input,
    output,
    total,
    cached: cached != null && (input == null || cached <= input) ? cached : null,
    reasoning: reasoning != null && (output == null || reasoning <= output) ? reasoning : null,
  };
}

export function createRequestLifecycle(history) {
  const contexts = new AsyncLocalStorage();

  function handle(request, reply, measure, dispatch) {
    const context = {
      controller: new AbortController(),
      start: performance.now(),
      at: new Date().toISOString(),
      id: randomUUID(),
      model: null,
      measured: measure,
      streaming: false,
      firstOutputMs: null,
      usage: null,
      upstreamHttp: null,
      error: null,
      doneMarker: false,
      upstreamFailed: false,
      finalized: false,
    };
    if (measure) reply.setHeader("X-Proxy-Request-Id", context.id);

    function record(complete) {
      if (context.finalized) return;
      context.finalized = true;
      const timeout = context.deadline?.aborted && (context.deadline.reason?.name === "TimeoutError");
      let outcome = context.error;
      if (!outcome && timeout) outcome = "upstream_timeout";
      if (!outcome && context.upstreamFailed) outcome = "upstream_stream_error";
      if (!outcome && !complete) outcome = "client_cancelled";
      if (!outcome) outcome = reply.statusCode < 400 ? "ok" : "proxy_http_error";
      if (context.measured && context.model) {
        history.add({
          id: context.id, at: context.at, model: context.model, streaming: context.streaming,
          status: reply.headersSent ? reply.statusCode : null, upstreamHttp: context.upstreamHttp,
          outcome, durationMs: Math.round(performance.now() - context.start),
          firstOutputMs: context.firstOutputMs, doneMarker: context.streaming ? context.doneMarker : null,
          usage: context.usage,
        });
      }
    }

    reply.once("finish", () => record(true));
    reply.once("close", () => {
      if (reply.writableFinished) return;
      context.controller.abort(new DOMException("Client disconnected.", "AbortError"));
      record(false);
    });
    contexts.run(context, dispatch);
  }

  return { handle, current: () => contexts.getStore() };
}

function usageObserver(context, sse) {
  const decoder = new TextDecoder();
  let buffer = "";
  let skipped = false;
  let bytes = 0;

  function inspect(payload) {
    try {
      const value = JSON.parse(payload);
      if (value.error && !context.error) context.error = "upstream_stream_error";
      const usage = normalizeUsage(value.usage);
      if (usage) context.usage = usage;
      if (sse && context.firstOutputMs == null && value.choices?.some(
        choice => typeof choice.delta?.content === "string" && choice.delta.content.length > 0
      )) {
        context.firstOutputMs = Math.round(performance.now() - context.start);
      }
    } catch {
      // Metrics never change the upstream response or report guessed token counts.
    }
  }

  function consumeEvents(text) {
    buffer += text;
    let separator;
    while ((separator = /\r?\n\r?\n/.exec(buffer))) {
      const frame = buffer.slice(0, separator.index);
      buffer = buffer.slice(separator.index + separator[0].length);
      if (!skipped) {
        const data = frame.split(/\r?\n/).filter(line => line.startsWith("data:"))
          .map(line => line.slice(5).trimStart()).join("\n");
        if (data.trim() === "[DONE]") context.doneMarker = true;
        else if (data) inspect(data);
      }
      skipped = false;
    }
    if (buffer.length > responseBytes) {
      buffer = buffer.slice(-4);
      skipped = true;
    }
  }

  return {
    push(chunk) {
      if (sse) consumeEvents(decoder.decode(chunk, { stream: true }));
      else {
        bytes += chunk.byteLength;
        if (bytes > responseBytes) buffer = "";
        else buffer += decoder.decode(chunk, { stream: true });
      }
    },
    finish() {
      if (sse) consumeEvents(decoder.decode() + "\n\n");
      else if (bytes <= responseBytes) inspect(buffer + decoder.decode());
    },
  };
}

export function observeChatResponse(response, context) {
  if (!response.body || !context?.measured) return response;
  const type = response.headers.get("content-type") ?? "";
  const sse = /^text\/event-stream\b/i.test(type);
  if (!sse && !type.includes("json")) return response;
  const observer = usageObserver(context, sse);
  const reader = response.body.getReader();
  const body = new ReadableStream({
    async pull(controller) {
      try {
        const result = await reader.read();
        if (result.done) {
          observer.finish();
          controller.close();
        } else {
          observer.push(result.value);
          controller.enqueue(result.value);
        }
      } catch (error) {
        context.upstreamFailed = !context.controller.signal.aborted;
        controller.error(error);
      }
    },
    cancel(reason) {
      return reader.cancel(reason).catch(() => {});
    },
  });
  return new Response(body, { status: response.status, headers: response.headers });
}

export function markModel(context, body) {
  if (!context) return;
  context.model = typeof body?.model === "string" && modelPattern.test(body.model) ? body.model : "unknown";
  context.streaming = body?.stream === true;
}
