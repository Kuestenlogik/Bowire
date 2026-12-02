import { test, expect, type Page } from '@playwright/test';

/**
 * A benchmark run in the Benchmarks rail, from the method's context menu to
 * the result panel.
 *
 * #1121 — for months every run stopped at its first iteration on a
 * ReferenceError, and no spec ran one, so nothing noticed. This one runs a
 * benchmark end to end and fails on any page error.
 *
 * #620 — an MCP tool is a server-streaming method (progress, then the
 * result), so the run is streamed and the panel carries the time to first
 * chunk beside the latency.
 *
 * Driven by a Tool of its own on :5196, pointed at the MCP sample (:5190)
 * that config starts for mcp-tasks.spec.ts: the Benchmarks rail ships with
 * the Tool, not with the sample's embedded workbench.
 */

const WORKBENCH = 'http://localhost:5196/';

test.setTimeout(90_000);

async function benchmarkTool(page: Page, tool: string): Promise<void> {
    await page.locator('.bowire-rail-btn[data-rail-mode-id="discover"]').click();
    const method = page.locator(`.bowire-method-item[data-method="${tool}"]`).first();
    await expect(method).toBeVisible({ timeout: 30_000 });
    await method.click({ button: 'right' });
    await page.locator('.bowire-context-menu-item')
        .filter({ hasText: /Benchmark this method|Diese Methode messen/ }).first().click();
    await expect(page.locator('.bowire-rail-btn[data-rail-mode-id="benchmarks"]')).toHaveClass(/active/);
}

test.describe('Benchmarks rail run', () => {
    test('a streamed tool runs to the end and reports latency and time to first chunk', async ({ page }) => {
        const pageErrors: string[] = [];
        page.on('pageerror', (e) => pageErrors.push(e.message));

        await page.goto(WORKBENCH, { waitUntil: 'domcontentloaded' });
        await page.waitForSelector('#bowire-app', { timeout: 30_000 });
        await benchmarkTool(page, 'echo');

        // The default phase (100 calls) takes a couple of seconds on echo.
        await page.locator('button', { hasText: /Run benchmark|Benchmark starten/ }).click();

        const firstChunk = page.locator('[data-bench-section="first-chunk"]');
        await expect(firstChunk).toBeVisible({ timeout: 60_000 });
        await expect(firstChunk.locator('.bowire-ws-detail-stats')).toBeVisible();
        await expect(page.getByText(/\d+ OK · 0 (err|Fehler)/)).toBeVisible();
        expect(pageErrors).toEqual([]);
    });
});
