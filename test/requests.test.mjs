import { test } from "node:test";
import assert from "node:assert/strict";
import { once } from "node:events";
import { createServer } from "node:http";
import { setTimeout as delay } from "node:timers/promises";
import { createRequestLifecycle, normalizeUsage, observeChatResponse } from "../analytics/requests.mjs";

test("upstream usage preserves subsets and leaves absent counts unknown", () => {
  assert.equal(normalizeUsage(null), null);
  assert.deepEqual(normalizeUsage({
    prompt_tokens: 600, completion_tokens: 95, prompt_tokens_details: { cached_tokens: 500 },
    completion_tokens_details: { reasoning_tokens: 15 },
  }), { input: 600, output: 95, total: 695, cached: 500, reasoning: 15 });
  assert.deepEqual(normalizeUsage({ total_tokens: 40 }), {
    input: null, output: null, total: 40, cached: null, reasoning: null,
  });
});

test("SSE splits correctly, reports actual usage and keeps the original wire bytes", async () => {
  const encoder = new TextEncoder();
  const fragments = [
    'data: {"choices":[{"delta":{"content":"hi"}}]}\r',
    '\n\r\ndata: {"usage":{"prompt_tokens":32,"completion_tokens":2,"prompt_cache_hit_tokens":24}}\n\n',
    "data: [DONE]\n\n",
  ];
  const source = new ReadableStream({
    start(controller) {
      for (const fragment of fragments) controller.enqueue(encoder.encode(fragment));
      controller.close();
    },
  });
  const context = { measured: true, start: performance.now(), firstOutputMs: null, controller: new AbortController() };
  const response = observeChatResponse(new Response(source, { headers: { "Content-Type": "text/event-stream" }}), context);
  assert.equal(await response.text(), fragments.join(""));
  assert.equal(context.usage.total, 34);
  assert.equal(context.usage.cached, 24);
  assert.ok(context.firstOutputMs >= 0);
  assert.equal(context.doneMarker, true);
});

test("client close aborts its own request, while a normal completion leaves children alone", async t => {
  const rows = [];
  const lifecycle = createRequestLifecycle({ add: row => rows.push(row) });
  const signals = [];
  const server = createServer((request, reply) => lifecycle.handle(request, reply, true, () => {
    const context = lifecycle.current();
    context.model = "fixture";
    signals.push(context.controller.signal);
    if (request.url === "/done") reply.end("ready");
    else reply.write("one chunk");
  }));
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  t.after(() => { server.closeAllConnections(); server.close(); });
  const base = "http://127.0.0.1:" + server.address().port;
  const response = await fetch(base + "/done");
  assert.equal(await response.text(), "ready");
  const controller = new AbortController();
  const second = await fetch(base + "/cancel", { signal: controller.signal });
  const read = second.body.getReader();
  await read.read();
  controller.abort();
  for (let i = 0; i < 40 && !signals[1]?.aborted; i++) await delay(15);
  assert.equal(signals[0].aborted, false);
  assert.equal(signals[1].aborted, true);
  assert.equal(rows[0].outcome, "ok");
  assert.equal(rows[1].outcome, "client_cancelled");
  assert.ok(second.headers.get("x-proxy-request-id"));
});
