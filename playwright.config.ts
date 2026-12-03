import { defineConfig, devices } from '@playwright/test';
import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

/**
 * Bowire Playwright E2E config.
 *
 * Targets the standalone Tool at http://localhost:5180. The Tool is
 * expected to be running already (`dotnet run` on
 * src/Kuestenlogik.Bowire.Tool); the harness doesn't auto-spawn it
 * because the build cycle is long and the user typically keeps a
 * dev instance up across iterations.
 *
 * Specs live under tests/e2e/ and follow the manual walkthrough
 * (docs/testing/manual-walkthrough.md). Each spec is independent —
 * beforeEach wipes localStorage so order doesn't matter.
 */
// #356 — auto-spawn the Tool unless the operator points us at their own
// instance via BOWIRE_BASE_URL, so `npm run test:e2e` works from a clean
// checkout with no manual `dotnet run` step first.
const BASE_URL = process.env.BOWIRE_BASE_URL || 'http://localhost:5180';

// A storage root of the run's own (#638 fallout). The suite drives real
// endpoints, and the servers it spawns wrote into the developer's own
// ~/.bowire: plugin-visibility.spec.ts hid a protocol there and never put it
// back, so the workbench a person opened afterwards was missing AMQP — and
// the spec itself failed on every run after the first, because the protocol
// it sets out to hide was already hidden. BOWIRE_DATA_DIR is read in exactly
// one place (BowirePathResolver), so pointing the spawned servers at a temp
// directory moves every store at once.
//
// Only the servers this config starts. A dev who points the run at their own
// instance with BOWIRE_BASE_URL keeps their storage, which is the point of
// that variable.
const DATA_DIR = mkdtempSync(join(tmpdir(), 'bowire-e2e-'));
// #740 — the suite is one client IP driving 59 specs, and Bowire throttles
// /api/* at 600 requests per 60 s per IP (BrowserUiHost, after #637). A full
// run goes past that, /api/protocols starts answering 429, and the workbench
// quietly renders a Protocols page with nothing on it — which is how
// plugin-visibility.spec.ts came to skip itself in every full run while
// passing on its own.
//
// Off for the spawned servers only. The limiter exists for an abusive client
// on a shared instance, which a test suite on loopback is not, and leaving it
// on means the suite measures the limiter rather than the workbench.
const serverEnv = {
    ...process.env,
    BOWIRE_DATA_DIR: DATA_DIR,
    Bowire__RateLimit__Enabled: 'false',
};

export default defineConfig({
    testDir: './tests/e2e',
    fullyParallel: false,
    forbidOnly: !!process.env.CI,
    retries: process.env.CI ? 1 : 0,
    workers: 1,
    reporter: process.env.CI ? [['list'], ['html', { open: 'never' }]] : 'list',
    timeout: 30_000,
    expect: { timeout: 5_000 },
    use: {
        baseURL: BASE_URL,
        actionTimeout: 5_000,
        navigationTimeout: 15_000,
        trace: 'retain-on-failure',
        screenshot: 'only-on-failure',
        video: 'retain-on-failure',
        colorScheme: 'dark',
        ignoreHTTPSErrors: true,
        viewport: { width: 1440, height: 900 }
    },
    // Edge alongside the bundled Chromium: the workbench ships to Windows
    // desktops where Edge is what people have, and the two are the same
    // engine with different stable channels — a rendering or API gap
    // between them is exactly the kind of thing a Chromium-only run misses.
    // Run one with `--project=msedge`.
    // The viewport is repeated per project on purpose. A device preset brings
    // its own (1280x720), and project-level `use` wins over the shared block
    // above — so the 1440x900 declared there never applied to either project.
    // It matters: at 720 the rail strip drops entries, and a spec that clicks
    // one fails with "element is not visible" and no hint why.
    projects: [
        {
            name: 'chromium',
            use: { ...devices['Desktop Chrome'], viewport: { width: 1440, height: 900 } },
        },
        {
            name: 'msedge',
            use: { ...devices['Desktop Edge'], channel: 'msedge', viewport: { width: 1440, height: 900 } },
        },
    ],
    // reuseExistingServer keeps a dev instance already on :5180 (local
    // iterations) rather than fighting over the port; in CI it always
    // spawns a fresh one.
    //
    // The SSE sample is a second server because streaming-layout.spec.ts
    // needs a live stream to fill the frame list, and the flagship
    // harbor-demo lives in Bowire.Samples — not available in CI. This one
    // is a slnx member, so CI already builds it. It starts even when the
    // operator points the run at their own Tool via BOWIRE_BASE_URL: that
    // variable says where the workbench is, not that the sample is
    // running. Probing /bowire rather than /events on purpose — /events is
    // an endless text/event-stream and the readiness check would never see
    // the response close.
    webServer: [
        ...(process.env.BOWIRE_BASE_URL ? [] : [{
            command: 'dotnet run --project src/Kuestenlogik.Bowire.Tool -c Release -- --port 5180 --no-browser',
            url: BASE_URL,
            timeout: 180_000,
            reuseExistingServer: !process.env.CI,
            env: serverEnv
        }]),
        {
            command: 'dotnet run --project samples/Kuestenlogik.Bowire.Sample.Sse -c Release',
            url: 'http://localhost:5186/bowire',
            timeout: 180_000,
            reuseExistingServer: !process.env.CI,
            env: serverEnv
        },
        // soap-invoke.spec.ts drives a request form all the way to a server
        // that answers with a computed value — the one assertion that catches
        // an envelope which dropped its arguments. That needs a workbench
        // already pointed at the WSDL, so it gets one of its own on 5191
        // rather than changing the shared instance on 5180, whose empty-state
        // specs depend on having no URL configured.
        {
            command: 'dotnet run --project samples/Kuestenlogik.Bowire.Sample.Soap -c Release',
            url: 'http://localhost:5195/bowire',
            timeout: 180_000,
            reuseExistingServer: !process.env.CI,
            env: serverEnv
        },
        // mcp-tasks.spec.ts drives MCP tasks end to end: the MCP sample is a
        // task-capable server and hosts its own workbench at /bowire with
        // the server already in the Sources rail.
        {
            command: 'dotnet run --project samples/Kuestenlogik.Bowire.Sample.Mcp -c Release',
            url: 'http://localhost:5190/bowire',
            timeout: 180_000,
            reuseExistingServer: !process.env.CI,
            env: serverEnv
        },
        // descriptor-set-upload.spec.ts needs a gRPC server that does not
        // answer reflection (#991). `--hardened` is the sample without its
        // workbench and without the reflection service: only h2c on :5183, so
        // there is no page to wait for and the port is the readiness signal.
        {
            command: 'dotnet run --project samples/Kuestenlogik.Bowire.Sample.Grpc -c Release -- --hardened',
            port: 5183,
            timeout: 180_000,
            reuseExistingServer: !process.env.CI,
            env: serverEnv
        },
        // benchmark-run.spec.ts runs a benchmark end to end (#1121, #620). The
        // Benchmarks rail ships with the Tool, not with the MCP sample's own
        // workbench, so a Tool of its own on 5196 points at the sample's MCP
        // endpoint: its tools are finite server streams. Benchmarks live in a
        // workspace, so it starts with one.
        {
            command: 'dotnet run --project src/Kuestenlogik.Bowire.Tool -c Release -- '
                + '--port 5196 --no-browser --auto-create-initial-workspace --url mcp@http://localhost:5190/mcp '
                // #622 — the per-target run calls the sample under a second address.
                + '--allowed-server-url http://127.0.0.1:5190/mcp',
            url: 'http://localhost:5196/',
            timeout: 180_000,
            reuseExistingServer: !process.env.CI,
            // #621 — a price profile for the response-metric run.
            env: { ...serverEnv, Bowire__Benchmark__PriceProfiles__e2e__Rates__unit: '0.002' }
        },
        {
            command: 'dotnet run --project src/Kuestenlogik.Bowire.Tool -c Release -- '
                + '--port 5191 --no-browser --url soap@http://localhost:5195/Calculator.asmx?wsdl',
            url: 'http://localhost:5191/',
            timeout: 180_000,
            reuseExistingServer: !process.env.CI,
            env: serverEnv
        }
    ]
});
