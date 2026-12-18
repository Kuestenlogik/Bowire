import { test, expect, type Page } from '@playwright/test';

/**
 * #1242 — the assistant drawer follows the window. Below 1400 px it overlays
 * the workbench, and it used to be pinned to the viewport at a guessed topbar
 * height: it started below the topbar's real edge and ran over the status
 * bar, so it sat out of place whenever the window changed size.
 *
 * #1243 — the drawer has a splitter, as the left side panel has, and keeps
 * the width it was given.
 */

async function openAssistant(page: Page): Promise<void> {
    await page.goto('/', { waitUntil: 'domcontentloaded' });
    await page.getByRole('button', { name: 'Toggle Assistant' }).click();
    await expect(page.locator('#bowire-right-drawer')).toBeVisible();
}

async function geometry(page: Page) {
    return page.evaluate(() => {
        const drawer = document.getElementById('bowire-right-drawer')!.getBoundingClientRect();
        const topbar = document.querySelector('.bowire-topbar')!.getBoundingClientRect();
        const statusbar = document.querySelector('.bowire-statusbar')!.getBoundingClientRect();
        return {
            top: Math.round(drawer.top), bottom: Math.round(drawer.bottom),
            right: Math.round(drawer.right), width: Math.round(drawer.width),
            topbarBottom: Math.round(topbar.bottom), statusbarTop: Math.round(statusbar.top),
            viewport: window.innerWidth,
        };
    });
}

test('the drawer fills the space between topbar and status bar at every window size', async ({ page }) => {
    await page.setViewportSize({ width: 1600, height: 900 });
    await openAssistant(page);
    for (const size of [{ width: 1600, height: 900 }, { width: 1200, height: 700 }, { width: 900, height: 600 }, { width: 1900, height: 1000 }]) {
        await page.setViewportSize(size);
        await expect.poll(async () => {
            const g = await geometry(page);
            return [g.top - g.topbarBottom, g.bottom - g.statusbarTop, g.right - g.viewport];
        }, { message: `${size.width}x${size.height}` }).toEqual([0, 0, 0]);
    }
});

test('the splitter widens the drawer, and the width outlives a reload', async ({ page }) => {
    await page.setViewportSize({ width: 1600, height: 900 });
    await openAssistant(page);
    const before = (await geometry(page)).width;

    const splitter = page.getByRole('separator', { name: 'Resize the drawer' });
    const box = (await splitter.boundingBox())!;
    await page.mouse.move(box.x + box.width / 2, box.y + 200);
    await page.mouse.down();
    await page.mouse.move(box.x + box.width / 2 - 150, box.y + 200, { steps: 6 });
    await page.mouse.up();

    await expect.poll(async () => (await geometry(page)).width).toBe(before + 150);

    await page.reload({ waitUntil: 'domcontentloaded' });
    await expect(page.locator('#bowire-right-drawer')).toBeVisible();
    await expect.poll(async () => (await geometry(page)).width).toBe(before + 150);
});

test('the keyboard moves the splitter, and a double click restores the default width', async ({ page }) => {
    await page.setViewportSize({ width: 1600, height: 900 });
    await openAssistant(page);
    const before = (await geometry(page)).width;

    const splitter = page.getByRole('separator', { name: 'Resize the drawer' });
    await splitter.focus();
    await page.keyboard.press('ArrowLeft');
    await page.keyboard.press('ArrowLeft');
    await expect.poll(async () => (await geometry(page)).width).toBe(before + 32);

    await splitter.dblclick();
    await expect.poll(async () => (await geometry(page)).width).toBe(before);
});

test('the splitter never takes the main pane below its own room', async ({ page }) => {
    await page.setViewportSize({ width: 1600, height: 900 });
    await openAssistant(page);
    const splitter = page.getByRole('separator', { name: 'Resize the drawer' });
    const box = (await splitter.boundingBox())!;
    await page.mouse.move(box.x + box.width / 2, box.y + 200);
    await page.mouse.down();
    await page.mouse.move(10, box.y + 200, { steps: 6 });
    await page.mouse.up();
    // 70 % of 1600 px.
    await expect.poll(async () => (await geometry(page)).width).toBe(1120);
});
