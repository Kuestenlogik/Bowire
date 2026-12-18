import { test, expect, type Page } from '@playwright/test';

/**
 * #1238 — a message sent in the assistant drawer shows at once, then the
 * answer. Once the workbench had rendered, the chat redrew a copy of its
 * transcript that was never on the page: the message and "Thinking…" showed
 * only after the drawer was closed and opened again.
 *
 * The model is answered here. What this suite can show that the C# tests
 * cannot is the path from Send to the transcript on screen.
 */

/**
 * The status is held until the drawer is open, as on a slow host: its arrival
 * renders the workbench again, which is what left the chat drawing off-page.
 */
async function answerTheModel(page: Page): Promise<{ status: () => void; answer: () => void }> {
    let answer: () => void = () => {};
    let status: () => void = () => {};
    const answered = new Promise<void>((resolve) => { answer = resolve; });
    const statusGiven = new Promise<void>((resolve) => { status = resolve; });
    await page.route('**/api/ai/status**', async (route) => {
        await statusGiven;
        await route.fulfill({ json: { hasClient: true, hostManaged: false, providerId: 'ollama', endpoint: 'http://localhost:11434', model: 'qwen3:8b', hasApiKey: false, autoDetectLocal: false, hasOverride: false },
        });
    });
    await page.route('**/api/ai/chat', async (route) => {
        await answered;
        await route.fulfill({ json: { content: 'Flying north.', toolCalls: [] } });
    });
    return { status, answer };
}

test('a sent message shows at once, and the answer when it comes', async ({ page }) => {
    const held = await answerTheModel(page);
    await page.goto('/', { waitUntil: 'domcontentloaded' });
    await page.getByRole('button', { name: 'Toggle Assistant' }).click();
    const drawer = page.getByRole('complementary', { name: 'Assistant' });
    await expect(drawer).toBeVisible();
    held.status();
    const input = drawer.locator('.bowire-ai-chat-input');
    await expect(input).toBeVisible();
    // The workbench renders again while the drawer stays open — the control
    // rail does it with every reading. Opening and closing the console is a
    // render a person can cause.
    const consoleToggle = page.getByRole('button', { name: 'Toggle console' });
    await consoleToggle.click();
    await consoleToggle.click();

    await input.fill('Fly 500 m north.');
    await drawer.locator('.bowire-ai-chat-send').click();

    await expect(drawer.locator('.bowire-ai-chat-msg-user')).toContainText('Fly 500 m north.');
    await expect(drawer.locator('.bowire-ai-chat-pending')).toBeVisible();

    held.answer();
    await expect(drawer.locator('.bowire-ai-chat-msg-assistant').last()).toContainText('Flying north.');
    await expect(drawer.locator('.bowire-ai-chat-pending')).toHaveCount(0);
});
