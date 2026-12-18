import { test, expect } from '@playwright/test';
import { bootFresh, createWorkspaceViaDialog, openRail, readActiveWorkspaceId } from './helpers';

/**
 * #1062 — pre-request and post-response scripts run in the workbench, under
 * its real Content-Security-Policy.
 *
 * Every earlier check of the script runtime missed that no script ran in the
 * page at all: unit tests call the runtime outside a page, and
 * `page.evaluate` is exempt from the page's policy. So nothing here evaluates
 * a script from the test: the collection is stored through the API, and the
 * run is a click. The scripts run in QuickJS (script-sandbox.js), and the
 * page's policy still refuses 'unsafe-eval'.
 *
 * The requests go to this server's own GET /api/project, which answers
 * {"found":false} when no manifest is open.
 */
test.use({ locale: 'en-US' });

test('a collection run executes its items\' scripts under the page\'s policy', async ({ page, baseURL }) => {
    const cspViolations: string[] = [];
    page.on('console', (msg) => {
        if (/Content Security Policy/i.test(msg.text())) cspViolations.push(msg.text());
    });

    await bootFresh(page);
    await page.locator('#bowire-welcome-create-btn').click();
    await createWorkspaceViaDialog(page, 'Scripts', 'empty');
    await expect(page.locator('.bowire-ws-create-dialog')).toHaveCount(0);
    const wsId = await readActiveWorkspaceId(page);
    expect(wsId).toBeTruthy();

    const target = new URL('/api/project', baseURL).toString();
    const item = (id: string, name: string, preScript: string, postScript: string) => ({
        id, name, protocol: 'rest', service: '', method: 'GET', methodType: 'Unary',
        serverUrl: target, urlMode: 'inline', messages: [''], body: '', metadata: {},
        kind: 'request-builder', preScript, postScript,
    });
    const put = await page.request.put(`/api/collections?workspaceId=${encodeURIComponent(wsId!)}`, {
        data: {
            collections: [{
                id: 'col_scripts', name: 'Scripts check', items: [
                    item('ci_1', 'passes',
                        "ctx.request.headers.set('X-Check', '1062'); ctx.request.query.set('probe', 'yes');",
                        "ctx.assert.equal(ctx.response.json().found, false, 'found'); ctx.vars.captured.checked = true;"),
                    item('ci_2', 'post fails', '', "ctx.assert.equal(ctx.response.json().found, true, 'found');"),
                    item('ci_3', 'pre fails', "throw new Error('no signing key');", ''),
                ],
            }],
        },
    });
    expect(put.ok()).toBeTruthy();

    // Reload so the workbench reads the stored collection.
    await page.reload({ waitUntil: 'domcontentloaded' });
    await page.waitForSelector('#bowire-app.bowire-app-ready');

    const invokes: string[] = [];
    page.on('request', (req) => {
        if (new URL(req.url()).pathname.endsWith('/api/v1/invoke')) invokes.push(decodeURIComponent(req.url()) + ' ' + (req.postData() || ''));
    });

    await openRail(page, 'workspaces');
    await page.getByText('Scripts check', { exact: true }).first().click();
    await page.getByRole('button', { name: 'Run All' }).click();

    await expect(page.getByText('1 / 3 passed')).toBeVisible({ timeout: 15_000 });
    const badges = page.locator('.bowire-recording-step-status');
    await expect(badges.nth(0)).toHaveText('PASS');
    await expect(badges.nth(1)).toHaveText('FAIL');
    await expect(badges.nth(2)).toHaveText('FAIL');

    // The failing pre-request script stopped its call: two calls for three
    // items, and the first carries what its script added.
    expect(invokes).toHaveLength(2);
    expect(invokes[0]).toContain('probe=yes');
    expect(invokes[0]).toContain('"X-Check":"1062"');

    expect(cspViolations).toEqual([]);
});

// #1111 — a script awaits a request of its own: it goes out through
// the invoke rpc like any other call of the workbench, the script continues with
// its answer, the request scope reaches the post-response script, and the
// collection scope is stored with the collection.
test('a script awaits ctx.sendRequest, and its scopes carry and are stored', async ({ page, baseURL }) => {
    const cspViolations: string[] = [];
    page.on('console', (msg) => {
        if (/Content Security Policy/i.test(msg.text())) cspViolations.push(msg.text());
    });

    await bootFresh(page);
    await page.locator('#bowire-welcome-create-btn').click();
    await createWorkspaceViaDialog(page, 'Scripts async', 'empty');
    await expect(page.locator('.bowire-ws-create-dialog')).toHaveCount(0);
    const wsId = await readActiveWorkspaceId(page);
    expect(wsId).toBeTruthy();

    const target = new URL('/api/project', baseURL).toString();
    const put = await page.request.put(`/api/collections?workspaceId=${encodeURIComponent(wsId!)}`, {
        data: {
            collections: [{
                id: 'col_async', name: 'Async check', vars: { runs: 4 }, items: [{
                    id: 'ci_async', name: 'logs in first', protocol: 'rest', service: '', method: 'GET', methodType: 'Unary',
                    serverUrl: target, urlMode: 'inline', messages: [''], body: '', metadata: {}, kind: 'request-builder',
                    preScript: "var login = await ctx.sendRequest({ url: '" + target + "?login=1' });"
                        + " ctx.request.headers.set('X-Login', String(login.json().found));"
                        + " ctx.vars.request.loginStatus = login.status;"
                        + " ctx.vars.collection.runs = ctx.vars.collection.runs + 1;",
                    postScript: "ctx.assert.equal(ctx.vars.request.loginStatus, '200', 'login status');",
                }],
            }],
        },
    });
    expect(put.ok()).toBeTruthy();

    await page.reload({ waitUntil: 'domcontentloaded' });
    await page.waitForSelector('#bowire-app.bowire-app-ready');

    const invokes: string[] = [];
    page.on('request', (req) => {
        if (new URL(req.url()).pathname.endsWith('/api/v1/invoke')) invokes.push(decodeURIComponent(req.url()) + ' ' + (req.postData() || ''));
    });

    await openRail(page, 'workspaces');
    await page.getByText('Async check', { exact: true }).first().click();
    await page.getByRole('button', { name: 'Run All' }).click();

    await expect(page.getByText('1 / 1 passed')).toBeVisible({ timeout: 15_000 });

    // The script's own request first, then the item's call with its header.
    expect(invokes).toHaveLength(2);
    expect(invokes[0]).toContain('login=1');
    expect(invokes[1]).toContain('"X-Login":"false"');

    // The collection scope, stored with the collection.
    await expect.poll(async () => {
        const res = await page.request.get(`/api/collections?workspaceId=${encodeURIComponent(wsId!)}`);
        const doc = await res.json();
        return doc.collections?.find((c: { id: string }) => c.id === 'col_async')?.vars?.runs;
    }, { timeout: 10_000 }).toBe(5);

    expect(cspViolations).toEqual([]);
});

// #1176 — a gRPC item's ctx.deadline.setSeconds is the call's deadline: the
// invoke carries it as InvokeRequest.deadline, and no grpc-timeout header.
// Nothing listens at the target; only the request that goes out is checked.
test('a gRPC script\'s ctx.deadline.setSeconds goes out as the call\'s deadline', async ({ page }) => {
    await bootFresh(page);
    await page.locator('#bowire-welcome-create-btn').click();
    await createWorkspaceViaDialog(page, 'Scripts deadline', 'empty');
    await expect(page.locator('.bowire-ws-create-dialog')).toHaveCount(0);
    const wsId = await readActiveWorkspaceId(page);
    expect(wsId).toBeTruthy();

    const put = await page.request.put(`/api/collections?workspaceId=${encodeURIComponent(wsId!)}`, {
        data: {
            collections: [{
                id: 'col_deadline', name: 'Deadline check', items: [{
                    id: 'ci_deadline', name: 'sets a deadline', protocol: 'grpc', service: 'pkg.Svc', method: 'Do', methodType: 'Unary',
                    serverUrl: 'http://127.0.0.1:9', urlMode: 'inline', messages: ['{}'], body: '{}', metadata: {}, kind: 'request-builder',
                    preScript: "ctx.metadata.set('x-script', 'ran'); ctx.deadline.setSeconds(4.5);",
                    postScript: '',
                }],
            }],
        },
    });
    expect(put.ok()).toBeTruthy();

    await page.reload({ waitUntil: 'domcontentloaded' });
    await page.waitForSelector('#bowire-app.bowire-app-ready');

    const invokes: Record<string, unknown>[] = [];
    page.on('request', (req) => {
        if (new URL(req.url()).pathname.endsWith('/api/v1/invoke')) invokes.push(JSON.parse(req.postData() || '{}'));
    });

    await openRail(page, 'workspaces');
    await page.getByText('Deadline check', { exact: true }).first().click();
    await page.getByRole('button', { name: 'Run All' }).click();

    await expect.poll(() => invokes.length, { timeout: 15_000 }).toBe(1);
    const sent = invokes[0];
    expect(sent.deadline).toBe('4.5s');
    expect(sent.metadata).toEqual({ 'x-script': 'ran' });
});

// #1111 — the same in a flow: the step's pre-request script awaits its own
// request, the request scope reaches the step's post-response script, and
// ctx.vars.collection is stored with the flow.
test('a flow step\'s script awaits ctx.sendRequest, and the flow keeps its scope', async ({ page, baseURL }) => {
    await bootFresh(page);
    await page.locator('#bowire-welcome-create-btn').click();
    await createWorkspaceViaDialog(page, 'Flow scripts async', 'empty');
    await expect(page.locator('.bowire-ws-create-dialog')).toHaveCount(0);
    const wsId = await readActiveWorkspaceId(page);
    expect(wsId).toBeTruthy();

    const target = new URL('/api/project', baseURL).toString();
    const put = await page.request.put(`/api/flows?workspaceId=${encodeURIComponent(wsId!)}`, {
        data: {
            flows: [{
                id: 'flow_async', name: 'Async flow', vars: { runs: 1 }, nodes: [{
                    id: 'n1', type: 'request', protocol: 'rest', service: '', method: 'GET', serverUrl: target, body: '',
                    preScript: "var login = await ctx.sendRequest({ url: '" + target + "?login=1' });"
                        + " ctx.request.headers.set('X-Login', String(login.json().found));"
                        + " ctx.vars.request.loginStatus = login.status;"
                        + " ctx.vars.collection.runs = ctx.vars.collection.runs + 1;",
                    postScript: "ctx.assert.equal(ctx.vars.request.loginStatus, '200', 'login status');",
                }],
            }],
        },
    });
    expect(put.ok()).toBeTruthy();

    await page.reload({ waitUntil: 'domcontentloaded' });
    await page.waitForSelector('#bowire-app.bowire-app-ready');

    const invokes: string[] = [];
    page.on('request', (req) => {
        if (new URL(req.url()).pathname.endsWith('/api/v1/invoke')) invokes.push(decodeURIComponent(req.url()) + ' ' + (req.postData() || ''));
    });

    await openRail(page, 'flows');
    await page.locator('#bowire-flow-item-flow_async').click();
    await page.getByRole('button', { name: 'Run', exact: true }).first().click();

    await expect.poll(() => invokes.length, { timeout: 15_000 }).toBe(2);
    expect(invokes[0]).toContain('login=1');
    expect(invokes[1]).toContain('"X-Login":"false"');

    await expect.poll(async () => {
        const res = await page.request.get(`/api/flows?workspaceId=${encodeURIComponent(wsId!)}`);
        const doc = await res.json();
        return doc.flows?.find((f: { id: string }) => f.id === 'flow_async')?.vars?.runs;
    }, { timeout: 10_000 }).toBe(2);
});
