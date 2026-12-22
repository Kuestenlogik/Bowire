---
title: Performance
summary: 'Bowire ships a built-in micro-benchmarker for any unary method. v2.1 ships the rail as `Kuestenlogik.Bowire.Benchmarking` (renamed from `Rail.Benchmarks`).'
---

# Performance Graphs

Bowire ships a built-in micro-benchmarker for any unary method. Configure the request body in the **Body** tab as usual, then switch to the **Performance** tab in the response pane to repeat the call N times and visualize the latency distribution.

## When you can use it

The Performance tab is **only visible for unary methods** -- it appears as a third tab in the response pane next to **Response** and **Response Metadata**. Streaming, client-streaming, and duplex channels don't show it because they don't have a single-call latency to measure.

## Running a benchmark

1. Pick a unary method
2. Fill in the request body in the **Body** tab and any metadata in the **Metadata** tab
3. Switch to the **Performance** tab
4. Set **Calls** (1 -- 10000) and **Concurrency** (1 -- 20)
5. Click **Run benchmark**

While the run is in progress:

- The progress bar shows `completed / total calls` and a percentage
- The progress bar shimmers to indicate active work
- A **Stop** button appears -- click it to cancel cleanly. Stats compute from whatever calls already completed.
- Stats and charts update live every ~2 % of progress (capped to keep the UI responsive for large N)

## What gets measured

Each iteration runs through the **full Bowire pipeline**:

- `${var}` substitution against the active environment
- `${now}`, `${uuid}`, and other system variables -- regenerated **per call**, so timestamps and IDs differ across iterations
- Auth helper from the active environment -- including JWT signing and OAuth token caching
- Whatever metadata you set in the Metadata tab

Latency is measured as the wall-clock time from the moment the `/api/v1/invoke` request leaves the browser to the moment the JSON response comes back. This includes Bowire's server-side dispatch overhead, but in practice that's small relative to gRPC round-trip time.

Failed calls (network errors, exceptions, error responses) **do not count** toward the latency stats -- they're tracked separately in the success / failed counters and the status distribution.

## Stats

After at least one successful call, the stats grid shows:

| Stat | Meaning |
|------|---------|
| **min** | Fastest call |
| **avg** | Arithmetic mean |
| **p50** | Median (50th percentile) |
| **p90** | 90th percentile |
| **p95** | 95th percentile |
| **p99** | 99th percentile |
| **max** | Slowest call |
| **throughput** | `success_count / total_seconds` (req/s) |
| **success** | Number of OK responses |
| **failed** | Network errors + non-success responses |
| **total** | Wall-clock duration of the whole run |
| **count** | Number of successful calls included in the percentile math |

Throughput is computed against the **wall-clock duration of the whole run**, so it reflects effective concurrency. With concurrency = 1 it's roughly `1000 / avg`. With concurrency = 10 it can be much higher if the server can handle parallel requests.

## Status distribution

Below the stats grid, every distinct status name (`OK`, `NotFound`, `Unavailable`, `Error`, `NetworkError`, ...) is listed with its occurrence count. Color-coded the same way as the action bar status indicators:

- **green** -- OK / success states
- **yellow** -- recoverable / client errors (NotFound, InvalidArgument, ...)
- **red** -- server errors and network failures

This is handy for catching intermittent failures: a 1000-call run that's "mostly fine" might still show 17 × `Unavailable` here.

## Latency histogram

The histogram bins all successful call latencies into 24 equal-width buckets between min and max. Each bar shows how many calls fell into that bucket. Hover any bar (the SVG `<title>` tooltip) for the exact range and count.

Two dashed vertical lines mark the **p50** (green) and **p95** (yellow) boundaries so you can read the shape of the distribution at a glance:

- **Tight cluster around p50, short tail** -- well-behaved service
- **Long right tail past p95** -- some calls are way slower than typical (GC pause? cold cache?)
- **Bimodal (two peaks)** -- two distinct paths through the code, e.g. cache hit vs miss

## Latency over time

The second chart plots latency against call index as a polyline. Same p50 / p95 markers, but as horizontal lines this time, so you can see how individual calls compare to the percentile boundaries.

Patterns to look for:

- **Flat line near p50** -- consistent performance
- **First few calls slow, then drops** -- warm-up effect (JIT, connection pool, cache priming)
- **Periodic spikes** -- background work, GC, or downstream throttling
- **Increasing trend** -- memory leak, connection exhaustion, or backpressure building up

For sequential runs (concurrency = 1) the X axis is also a time axis. With concurrency > 1 the indices reflect completion order, not start order, so the picture is fuzzier.

## Memory

Bowire keeps **only the per-call latency numbers**, never the response bodies, so memory stays bounded even for very large N. A 10 000-call run uses roughly 80 KB of latency data plus the SVG render.

The benchmark state is **in memory only** and is reset whenever you start a new run. Export a finished run as CSV, k6-summary JSON or OTLP metrics JSON from the run's menu if you need to keep it.

## From the CLI -- gating a pipeline on latency

The rail measures; `bowire bench run` measures **and gates**. Same method call, same percentile arithmetic (nearest-rank, so the number you read in the rail is the number CI compares against):

```bash
bowire bench run Weather/getCurrent -url rest@http://localhost:6000 \
  -n 500 -c 8 --warmup 20 \
  --threshold "p95 < 200" \
  --threshold "error-rate < 0.01" \
  --fail-on-threshold
```

```
  20 ok · 0 failed · 59.2 req/s · 337 ms total
  min 0.25ms   p50 0.5ms   p90 0.87ms   p95 3.96ms   p99 322ms   max 322ms   avg 16.74ms

  Thresholds
    FAIL  p95<0.001   (actual 3.96ms)
```

| Flag | Meaning |
|------|---------|
| `-n`, `--iterations` | How many calls to make (default 50). |
| `-c`, `--concurrency` | Calls in flight at once (default 1). |
| `--warmup` | Calls made and discarded first, so JIT and connection setup stay out of the percentiles. |
| `--threshold` | A budget: `metric operator value`. Repeatable. |
| `--fail-on-threshold` | Exit non-zero when any budget is breached -- the CI gate. |
| `--k6-summary <file>` | Write the run as k6-summary JSON, thresholds included. |

Metrics you can set a budget on: `p50`, `p90`, `p95`, `p99`, `avg`, `min`, `max`, `error-rate` (0..1), `throughput` (calls/second) and, for streaming methods, the `ttfc` metrics (see below). k6's own `p(95)` spelling parses too, so a budget can be copied straight out of a k6 script.

The `--k6-summary` export carries each budget the way k6 reports its own -- keyed by its source text inside the metric it constrains:

```json
"http_req_duration": {
  "values": { "p(95)": 3.9571, "…": 0 },
  "thresholds": { "p95<200": { "ok": true } }
}
```

so a dashboard that already ingests k6 summaries finds Bowire's budgets where it looks for k6's.

### Streaming methods -- time to first chunk

A server-streaming method (a gRPC server stream, an MCP tool that reports progress, an SSE endpoint) is measured from start to finish **and** to its first chunk. The total says how long the whole answer took; the first chunk says how long a caller waits before it sees anything. Both the CLI and the rail detect a streaming method from discovery and report both numbers:

```
  first chunk  min 9.7ms   p50 14ms   p90 21ms   p95 31ms   p99 77ms   max 412ms   avg 18ms
```

Budgets on the first chunk use the `ttfc` metrics: `ttfc` (the median), `ttfc-p50`, `ttfc-p90`, `ttfc-p95`, `ttfc-p99`, `ttfc-avg`, `ttfc-min`, `ttfc-max`:

```bash
bowire bench run bowire.samples.greeter.Greeter/SayHelloStream -url grpc@http://localhost:5183   -n 200 -c 4 --threshold "ttfc-p95 < 100" --threshold "p95 < 3000" --fail-on-threshold
```

A `ttfc` budget on a method that answers in one piece is refused with exit code 64: it has no first chunk to measure. The k6-summary export writes the first chunk as its own trend, `bowire_time_to_first_chunk`, and attaches `ttfc` budgets there. In the rail the run panel shows a *Time to first chunk* section next to the latency.

### The shape of a run -- degrading or uniformly flaky

`error-rate` is one number for the whole run. A target that fails one call in four from start to finish and one that passes for a while and then collapses can report the same 25%; the first is flaky, the second is running into a rate limit, an exhausted pool or a gateway that starts refusing. Every call keeps when it completed, and the summary shows the run bucketed over its wall clock:

```
  over time   10 × 412ms
    error rate   ▁▁▁▁▁▁▁▃██   0 … 1
    p95          ▁▁▂▂▂▃▄▆██   41ms … 980ms
```

The number of buckets follows the run's size, about the square root of the call count (4 to 40), so a short run is not a row of empty slices and a long one is not a single smear. A bucket with no successful call has no latency and shows as a blank.

Thresholds can speak about part of the run. Append `-first-half`, `-last-half`, `-first-quarter` or `-last-quarter` to any built-in metric:

```bash
bowire bench run Orders/create -url rest@http://localhost:5000 -n 2000 -c 8   --threshold "error-rate < 0.05"   --threshold "error-rate-last-quarter < 0.02"   --threshold "p95-last-half < 300" --fail-on-threshold
```

`error-rate-last-quarter < 0.02` fails a run that ended badly even when its total looks acceptable. A window takes the calls that completed in it; its throughput is counted over its share of the wall clock. A window in which no call completed breaches its budget: an empty last quarter is no evidence that the run ended well.

The k6-summary export carries the buckets under `bowire.timeline` (`bucketMs`, and per bucket `start`, `end`, `calls`, `errors`, `errorRate`, `p50`, `p95`). In the Benchmarks rail, the result shows error rate and p95 per bucket as bars, in the style of the monitoring rail's sparkline; hovering a bar shows its time slice and counts.

### Holding connections open -- WebSocket, SSE, server streams

Everything above measures calls that complete. A WebSocket, an SSE stream or a long-lived server stream is meant to stay open, and the question there is different: did it stay up, for how long, and who ended it. Traffic through a gateway, a CDN, a load balancer or an egress proxy shows the symptom as "it works, and then the connection drops". `bowire bench hold` opens connections and watches them:

```bash
bowire bench hold SSE/events -url sse@https://feeds.internal -n 50 --duration 10m   --quiet-after 30s --first-chunk-timeout 10s --reconnect   --threshold "survival > 0.95" --threshold "lifetime-min > 300" --threshold "gap-p95 < 5000"   --fail-on-threshold --k6-summary hold.json
```

```
  Hold   SSE/events   50 connections for 10m, reconnecting (up to 10 per connection)

  held as streams · 53 opened · 50 up at the end · 3 dropped · 1 quiet · 3 reconnects
  survival 0.94   lifetime   min 92.4s   p50 600.0s   p95 600.0s
  first chunk   p50 212ms   p95 380ms   max 951ms
  gaps   p50 1000ms   p95 1003ms   max 31.2s
  ended   closed-by-us 50 · closed-by-peer 3
    quiet: 1 held to the end but silent for 30s or longer, open rather than dropped
```

- Each connection is reported by its lifetime, its time to first chunk, how many chunks arrived, the gaps between them and how it ended: *closed by us* (still open when the hold ended), *closed by the peer* (the stream finished on its own), *error*, or *timeout* (nothing within `--first-chunk-timeout`).
- *Quiet* is not *dropped*. A connection held to the end that sent nothing for `--quiet-after` is open but silent; the gaps tell a quiet stream from a dead one.
- `--reconnect` replaces a connection that ends early (at most `--max-reconnects` times per connection), so the hold keeps its count open. Reconnects are counted, and *survival* counts only the first connections: a reconnect hides a drop from the listener, not from the report.
- Thresholds use the same grammar: `survival` (0..1), `lifetime-min` / `lifetime-p50` / `lifetime-p95` (seconds), `reconnects`, `dropped`, `quiet`, `gap-p50` / `gap-p95` / `gap-max` and `ttfc-p50` … `ttfc-max` (milliseconds). A latency threshold given to `hold`, or a hold threshold given to `run`, is refused before anything runs (exit code 64).
- A method that streams from the client side, a WebSocket among them, is held as a channel: `-d` is sent as its first message, for endpoints that answer only when spoken to. Anything else is held as a server stream. Where discovery does not list the method, the plugin is asked for a channel and a stream is used when it has none. `--transport stream|channel` overrides the choice.
- The k6-summary export writes `bowire_connection_lifetime` (seconds), `bowire_connection_gap`, `bowire_time_to_first_chunk`, `bowire_connection_survival` and the reconnect / dropped / quiet counters with their thresholds, and lists every connection under `bowire.connections`.

Every call of `bench run` and `bench hold`, and of a scheduled run, goes through the same invocation pipeline as `bowire call`, MCP and the workbench. A failed call or connection is reported with the same reason those report (`UPSTREAM_ERROR: connection reset`, `DEADLINE_EXCEEDED: …`). A host locked to its server URLs refuses a scheduled run on any other target before discovery or the first call, with `TARGET_NOT_ALLOWED`, as it refuses a call from the workbench.

The hold measures what arrives at Bowire's end of the connection. That is enough to compare two configurations of the same path; it does not judge an intermediary it cannot see.

### Values the response reports -- tokens, cost, retries

Every built-in metric comes from the clock. A server often reports more about itself: an OpenAI-compatible API returns `usage.prompt_tokens` and `usage.completion_tokens`, a gateway says how often it retried, a cache says whether it hit. `--metric` declares such a value as `name=expression`; it is read from every completed call's response and aggregated like a latency:

```bash
bowire bench run Chat/complete -url rest@http://localhost:8080 -n 200   --metric "tokens-out=usage.completion_tokens"   --metric "cost=usage.prompt_tokens * rate.input + usage.completion_tokens * rate.output"   --metric "retries=header[\"x-retry-count\"]"   --price-profile model-a   --threshold "cost-sum < 0.05" --threshold "tokens-out-p95 < 2000" --fail-on-threshold
```

```
  tokens-out   sum 51200   min 180   p50 256   p95 410   max 512   avg 256
  cost   sum 0.0412   min 0.00018   p50 0.0002   p95 0.00031   max 0.00038   avg 0.00021
  rates   model-a from configuration: input 0.000003, output 0.000015
```

An expression combines numbers, `+ - * /` and parentheses with references:

| Reference | Reads |
|-----------|-------|
| `usage.prompt_tokens`, `choices[0].usage.total` | A path into the JSON body. |
| `data[id=model-b].pricing.prompt` | The element of an array whose field has that value. |
| `["x-key"]`, `body.header` | A key that is not a plain name; `body.` where a key is called `header` or `rate`. |
| `header.name`, `header["x-retry-count"]` | A response header (case-insensitive). |
| `rate.name` | A rate of the run's price profile. |

A number, a string holding a number and a boolean (1 / 0) count; anything else, or a reference that is not there, leaves the value missing for that call. Missing values are reported once per metric with a count and the first reason (`missing in 20 of 200 responses: usage.completion_tokens is missing`) and do not fail the run. Failed calls are skipped, as they are for latency. A streamed call is read from its last chunk, where streams report their totals.

Thresholds read a declared metric as `name-sum`, `name-avg`, `name-min`, `name-max`, `name-p50` … `name-p99` or `name-count`. A threshold naming a metric no `--metric` declares, an expression that does not parse, and a `rate.name` the profile lacks all stop the run before the load starts (exit code 64).

#### Price profiles

Rates do not belong in a CI file. They live in configuration, one profile per model, under `Bowire:Benchmark:PriceProfiles` (an `appsettings.json` beside the run, or environment variables such as `Bowire__Benchmark__PriceProfiles__model-a__Rates__input`):

```json
{
  "Bowire": {
    "Benchmark": {
      "PriceProfiles": {
        "model-a": { "Rates": { "input": 0.0000030, "output": 0.0000150, "cache-read": 0.0000003 } },
        "router-b": {
          "Url": "https://router.example/api/v1/models",
          "Headers": { "Authorization": "Bearer …" },
          "Rates": {
            "input": "data[id=model-b].pricing.prompt",
            "output": "data[id=model-b].pricing.completion"
          }
        }
      }
    }
  }
}
```

The numbers above are placeholders. A profile with a `Url` takes the provider's own rates: each rate is a path into the provider's answer, read once when the run starts. Whichever source a profile uses, the rates a run used are recorded with it -- in the summary, in the k6 export under `bowire.priceProfile` (name, source, time, rates) and in the rail's result -- so a cost figure is only ever compared with one made at known rates.

The k6-summary export writes each declared metric as a trend of its own, `bowire_metric_<name>` (dashes become underscores), with `sum` and `missing` beside the percentiles; its thresholds attach there.

In the workbench, the Benchmarks rail has a *Response metrics* box (one `name=expression` per line) and a price-profile picker. The calls run in the browser; the expressions are evaluated by the server, by the same code as the CLI, and the run panel shows each metric beside the latency, with the rates it used.

A scheduled run takes the same flags. `bowire bench schedule add` stores `--metric` and `--price-profile` with the schedule, and refuses what `bench run` would refuse before the load starts: a metric that does not parse or is declared twice, a threshold naming a metric no `--metric` declares, and a `rate.name` the profile lacks. Each run resolves the profile again, so a provider's current rates apply. The run record keeps each metric's aggregates beside `p95` and `ttfcP95`, together with the rates it used (name, source, time). Thresholds on declared metrics hold as they do for `bench run`. When the profile is gone from the configuration by the time a run is due, the run does not happen and the host logs why. The rail's schedule list shows each metric's sum and p95 and the profile whose rates were used.

```bash
bowire bench schedule add nightly-cost --cron "0 3 * * *" --target chat.v1.Chat/Complete -url grpc@https://llm.internal \
  --metric "cost=usage.prompt_tokens * rate.input + usage.completion_tokens * rate.output" \
  --price-profile model-a --threshold "cost-sum < 0.50"
```

### Several targets in one run

Routing across backends (several models behind one OpenAI-compatible surface, a primary and a fallback, two regions) asks which of them is slower or dearer. `--target name=protocol@url` replaces `-url` and names each backend; one run measures them all and ends with a comparison:

```bash
bowire bench run Chat/complete -n 200   --target gpt-4o=rest@https://gw.internal/v1   --target qwen-max=rest@https://gw.internal/v1   -d @body.json --target-data qwen-max=@body-qwen.json   --metric "cost=usage.prompt_tokens * rate.input + usage.completion_tokens * rate.output"   --price-profile model-a --target-price-profile qwen-max=model-b   --threshold "p95 < 2000" --threshold "error-rate < 0.01" --fail-on-threshold
```

```
  Comparison
    target     ok   err      p50       p95       p99    rps   cost-sum   thresholds
    gpt-4o    200     0    412ms     890ms    1.21s    9.8       0.41         PASS
    qwen-max  200     3    388ms    2.31s     2.9s    10.1       0.12     FAIL 2/2
```

- Each target is measured on its own, one after the other, so one target's load does not colour another's numbers. Its full summary prints first, then the comparison.
- `-d` and `--price-profile` are shared; `--target-data name=…` and `--target-price-profile name=…` override them for one target, where the body (usually its `model` field) or the rates differ.
- Thresholds apply per target. Any failing target fails the run, and the error names the targets that failed.
- Every mistake is reported before any load starts (exit code 64): a target named twice, a target with no protocol, an override naming no target, `-url` together with `--target`.
- The k6-summary export writes each target's metrics as k6 submetrics tagged with it (`http_req_duration{target:gpt-4o}`, `bowire_metric_cost{target:qwen-max}`) with its thresholds attached there; `bowire.targets.<name>` carries whether it passed and the rates it used.

In the workbench, a method target in a benchmark has a *Name* and a *Server URL* of its own; left empty, it calls the server its service was discovered on. A run over several targets shows a *Per target* table: calls, errors, p50 / p95 / p99 and, for streamed targets, time to first chunk. A host locked to its server URL (`--url`, `LockServerUrl`) dials only allowed targets; list the other backends with `--allowed-server-url`.

### Per-request budget or aggregate budget?

Both exist, and they answer different questions:

- A **flow expectation** (`kind: latency`) is a **per-request** budget: *this specific call must answer within N ms*, checked on every execution of that step in `bowire test`. Use it when one slow call is a functional failure.
- A **benchmark threshold** is an **aggregate** budget over many calls: *the p95 across 500 calls must stay under N ms*. Use it when the distribution is what matters -- a single slow call is noise, a shifted p95 is a regression.

Reach for the flow expectation inside a functional suite, and for the benchmark threshold in a performance job.

## Tips

- **Use small N first** -- start with 100 calls to spot configuration mistakes before running 5000.
- **Watch the Console** -- the [Console / Log View](console.md) gets a single REQ entry at the start of the benchmark and a RES entry at the end with the totals. Individual calls are not logged (they would flood the buffer).
- **Bump concurrency carefully** -- the browser fetches go out simultaneously up to the concurrency limit. With high concurrency you're benchmarking your network stack and the server's ability to handle parallel requests, not single-call latency.
- **Combine with [Workspaces](workspaces.md)** -- benchmark the same call against Dev, then Staging, then Prod by switching workspaces. The results are not retained across switches, so screenshot or copy the stats first.
- **Compare percentiles, not averages** -- the average can hide a long tail. p99 is the number that matters for user-facing latency.
