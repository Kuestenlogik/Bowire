import { test, expect, type Page } from '@playwright/test';
import { bootFresh } from './helpers';

/**
 * Focus mode, in a browser (#1212).
 *
 * The unit test beside the fragment covers the decisions: the chord, the Esc
 * order in an armed control panel, what the floating rail offers. What only a
 * browser can show is the layout: that the chrome really steps aside and the
 * stage really gets the window, that the floating rail is clickable on top of
 * it, and that the choice survives a real reload.
 */

const APP = '#bowire-app.bowire-app-ready';

async function open(page: Page, query = ''): Promise<void> {
    await page.goto('/' + query, { waitUntil: 'domcontentloaded' });
    await page.waitForSelector(APP, { timeout: 20_000 });
}

async function activeRail(page: Page): Promise<string | null> {
    return await page.evaluate(() => {
        const btn = document.querySelector('.bowire-rail-btn.active[data-rail-mode-id]');
        return btn ? btn.getAttribute('data-rail-mode-id') : null;
    });
}

test.describe('Focus mode', () => {
    test.beforeEach(async ({ page }) => {
        await bootFresh(page);
        await open(page, '?rail=discover');
    });

    test('⛶ gives the stage the whole window, and the way out leads back', async ({ page }) => {
        await expect(page.locator('#bowire-topbar')).toBeVisible();
        await page.locator('#bowire-focus-mode-btn').click();

        await expect(page.locator('#bowire-app')).toHaveClass(/bowire-focus-mode/);
        await expect(page.locator('#bowire-topbar')).toBeHidden();
        await expect(page.locator('#bowire-statusbar')).toBeHidden();
        await expect(page.locator('#bowire-activity-rail')).toHaveCount(0);
        await expect(page.locator('.bowire-sidebar')).toHaveCount(0);
        await expect(page.locator('#bowire-focus-rail')).toBeVisible();

        // The stage spans the window from top to bottom.
        const body = await page.locator('#bowire-app-body').boundingBox();
        const viewport = page.viewportSize()!;
        expect(body!.y).toBeLessThanOrEqual(1);
        expect(body!.height).toBeGreaterThanOrEqual(viewport.height - 2);

        await page.screenshot({ path: 'test-results/focus-mode-discover.png' });

        await page.locator('#bowire-focus-rail-exit').click();
        await expect(page.locator('#bowire-app')).not.toHaveClass(/bowire-focus-mode/);
        await expect(page.locator('#bowire-topbar')).toBeVisible();
        await expect(page.locator('#bowire-activity-rail')).toBeVisible();
    });

    test('the floating rail switches rails without leaving focus mode', async ({ page }) => {
        await page.locator('#bowire-focus-mode-btn').click();
        await page.locator('#bowire-focus-rail [data-focus-rail-id="home"]').click();

        await expect(page.locator('#bowire-focus-rail [data-focus-rail-id="home"]')).toHaveClass(/\bactive\b/);
        await expect(page.locator('#bowire-app')).toHaveClass(/bowire-focus-mode/);

        await page.locator('#bowire-focus-rail-exit').click();
        await expect.poll(() => activeRail(page)).toBe('home');
    });

    test('the floating rail opens the command palette', async ({ page }) => {
        await page.locator('#bowire-focus-mode-btn').click();
        await page.locator('#bowire-focus-rail-palette').click();
        await expect(page.locator('#bowire-command-palette-input')).toBeFocused();
        // The first Esc closes the palette, not focus mode.
        await page.keyboard.press('Escape');
        await expect(page.locator('#bowire-omnibox-backdrop')).toHaveCount(0);
        await expect(page.locator('#bowire-app')).toHaveClass(/bowire-focus-mode/);
    });

    test('Esc and the chord leave; the chord enters', async ({ page }) => {
        await page.locator('#bowire-focus-mode-btn').click();
        await page.locator('#bowire-app-body').click({ position: { x: 600, y: 400 } });
        await page.keyboard.press('Escape');
        await expect(page.locator('#bowire-app')).not.toHaveClass(/bowire-focus-mode/);

        await page.keyboard.press('Control+Shift+F');
        await expect(page.locator('#bowire-app')).toHaveClass(/bowire-focus-mode/);
        await page.keyboard.press('Control+Shift+F');
        await expect(page.locator('#bowire-app')).not.toHaveClass(/bowire-focus-mode/);
    });

    test('survives a reload, like the open rail', async ({ page }) => {
        await page.locator('#bowire-focus-mode-btn').click();
        await open(page);
        await expect(page.locator('#bowire-app')).toHaveClass(/bowire-focus-mode/);
        await expect(page.locator('#bowire-focus-rail [data-focus-rail-id="discover"]')).toHaveClass(/\bactive\b/);
    });
});
