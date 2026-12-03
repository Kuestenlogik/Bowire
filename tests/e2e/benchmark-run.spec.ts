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
        // #623 — the run's shape: 100 calls make 10 buckets, one bar each.
        const timeline = page.locator('[data-bench-section="timeline"]');
        await expect(timeline.locator('svg[data-bench-timeline="errors"] rect')).toHaveCount(10);
        await expect(timeline.locator('svg[data-bench-timeline="p95"] rect')).toHaveCount(10);
        await expect(timeline.locator('svg[data-bench-timeline="errors"] rect.is-fail')).toHaveCount(0);
        expect(pageErrors).toEqual([]);
    });

    test('declared response metrics are read from each response at the pinned rates (#621)', async ({ page }) => {
        const pageErrors: string[] = [];
        page.on('pageerror', (e) => pageErrors.push(e.message));

        await page.goto(WORKBENCH, { waitUntil: 'domcontentloaded' });
        await page.waitForSelector('#bowire-app', { timeout: 30_000 });
        // add answers with the sum as text, which a metric reads as a number.
        await benchmarkTool(page, 'add');

        const metrics = page.locator('textarea.bowire-bench-metrics-input');
        await metrics.fill([
            'total=data.content[0].text',
            'cost=data.content[0].text * rate.unit + 1 * rate.unit',
            'absent=data.nothing',
        ].join('\n'));
        await metrics.press('Tab');
        const profile = page.locator('select.bowire-bench-price-profile');
        await expect(profile.locator('option[value="e2e"]')).toHaveCount(1);
        await profile.selectOption('e2e');

        await page.locator('button', { hasText: /Run benchmark|Benchmark starten/ }).click();

        const cost = page.locator('[data-bench-section="response-metric"][data-metric="cost"]');
        await expect(cost).toBeVisible({ timeout: 60_000 });
        await expect(page.locator('[data-bench-section="response-metric"][data-metric="total"] .bowire-ws-detail-stats')).toBeVisible();
        // The default body adds 0 and 0: each call costs exactly one unit.
        await expect(cost.locator('.bowire-ws-detail-stats')).toContainText('0.002');
        const absent = page.locator('[data-bench-section="response-metric"][data-metric="absent"]');
        await expect(absent.locator('[data-bench-metric-missing]')).toContainText('data.nothing is missing');
        await expect(page.locator('[data-bench-section="price-profile"]')).toContainText('unit 0.002');
        expect(pageErrors).toEqual([]);
    });

    test('one run measures the same method on two servers and compares them per target (#622)', async ({ page }) => {
        const pageErrors: string[] = [];
        page.on('pageerror', (e) => pageErrors.push(e.message));

        await page.goto(WORKBENCH, { waitUntil: 'domcontentloaded' });
        await page.waitForSelector('#bowire-app', { timeout: 30_000 });
        await benchmarkTool(page, 'add');

        const rows = page.locator('.bowire-envelope-target-row');
        await rows.nth(0).locator('input.bowire-bench-target-name').fill('discovered');
        await rows.nth(0).locator('input.bowire-bench-target-name').press('Tab');

        // A second target: the same tool, on the sample under another address.
        await page.locator('button.bowire-envelope-target-add-btn').click();
        await page.locator('.bowire-context-menu-item').filter({ hasText: /^(Method|Methode)$/ }).first().click();
        await expect(rows).toHaveCount(2);
        const service = await rows.nth(0).locator('select.bowire-envelope-field-select').nth(0).inputValue();
        await rows.nth(1).locator('select.bowire-envelope-field-select').nth(0).selectOption(service);
        await rows.nth(1).locator('select.bowire-envelope-field-select').nth(1).selectOption('add');
        const second = rows.nth(1);
        await expect(second.locator('.bowire-envelope-target-summary')).toContainText('/add');
        await second.locator('input.bowire-bench-target-name').fill('loopback');
        await second.locator('input.bowire-bench-target-name').press('Tab');
        await rows.nth(1).locator('input.bowire-bench-target-url').fill('http://127.0.0.1:5190/mcp');
        await rows.nth(1).locator('input.bowire-bench-target-url').press('Tab');
        await expect(rows.nth(1).locator('.bowire-envelope-target-summary')).toContainText('@ 127.0.0.1:5190');

        await page.locator('button', { hasText: /Run benchmark|Benchmark starten/ }).click();

        const table = page.locator('[data-bench-section="per-target"]');
        await expect(table).toBeVisible({ timeout: 60_000 });
        for (const name of ['discovered', 'loopback']) {
            const row = table.locator(`tr[data-bench-target="${name}"]`);
            await expect(row).toBeVisible();
            // Every call of each target answered, none failed.
            await expect(row.locator('td').nth(2)).toHaveText('0');
            await expect(row.locator('td').nth(4)).toContainText('ms');
        }
        expect(pageErrors).toEqual([]);
    });
});
