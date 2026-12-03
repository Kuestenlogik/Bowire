    // ---- Flows ----
    // Visual node-based editor for multi-step API interactions.
    // Node types:
    //   - Request: invoke a method (protocol, service, method, body)
    //   - Condition: branch on response — trueBranch[] / falseBranch[]
    //   - Delay: wait N seconds
    //   - Variable: set ${var} from response
    //   - Loop: repeat body[] N times or until condition
    //
    // Phase 2: branching conditions, loop nodes, response viewer,
    // import/export, recursive runner.

    const FLOWS_KEY = 'bowire_flows';
    let flowsList = [];
    let flowEditorSelectedId = null;
    // #362 — sidebar search + sort. Search is session-only (matches
    // Workspaces + the other rails); sort defaults to insertion order.
    let flowsSearchQuery = '';
    let flowsSortBy = '';
    // Results keyed by node.id: { [nodeId]: { pass, status, durationMs, response, error, iteration?, assertions? } }
    let flowRunResults = {};
    let flowRunActiveNodeId = null;
    let flowRunStatus = null; // null | 'running' | 'done' | 'stopped'
    let flowRunFlowId = null;
    let flowExpandedNodeId = null;
    let flowResultExpandedNodeId = null; // which node's response viewer is open
    let flowDragState = null;
    // Per-run variable store. Variable + Foreach + Request-extract nodes
    // write here; substituteVars (in history-env.js) reads it so ${name}
    // placeholders in any later node's body resolve at run-time. Cleared
    // at run start and pinned to the Watch-Panel in the canvas footer.
    let flowVars = {};

    function loadFlows() {
        try {
            var raw = localStorage.getItem(wsKey(FLOWS_KEY));
            var list = raw ? JSON.parse(raw) : [];
            // Migrate Phase 1 flows: ensure condition nodes have branch arrays
            for (var fi = 0; fi < list.length; fi++) {
                migrateNodes(list[fi].nodes);
            }
            return list;
        } catch { return []; }
    }

    function migrateNodes(nodes) {
        if (!nodes) return;
        for (var i = 0; i < nodes.length; i++) {
            var n = nodes[i];
            if (n.type === 'condition') {
                if (!n.trueBranch) n.trueBranch = [];
                if (!n.falseBranch) n.falseBranch = [];
                migrateNodes(n.trueBranch);
                migrateNodes(n.falseBranch);
            }
            if (n.type === 'loop') {
                if (!n.body) n.body = [];
                migrateNodes(n.body);
            }
        }
    }

    function persistFlows() {
        try { localStorage.setItem(wsKey(FLOWS_KEY), JSON.stringify(flowsList)); } catch {}
        scheduleFlowsDiskSync();
    }

    // #641 — flows reach the server now. They were the last major artifact
    // that never did, and each consequence looked like its own bug: two MCP
    // resources reading a file nothing wrote, `bowire test` unable to see
    // anything built here, flows missing from a git-native workspace, flows
    // outside the per-identity slot. Same shape the collections use — the
    // browser copy stays the in-flight cache, the file is the source of truth.
    function _flowsWsQuery() {
        var wsId = (typeof activeWorkspaceId === 'string' && activeWorkspaceId) ? activeWorkspaceId : '';
        if (!wsId) return '';
        var ws = (typeof activeWorkspace === 'function') ? activeWorkspace() : null;
        return '?workspaceId=' + encodeURIComponent(wsId)
            + (ws && ws.storageRoot ? '&storageRoot=' + encodeURIComponent(ws.storageRoot) : '');
    }

    // The same pair _flowsWsQuery puts in a query string, for the routes
    // that take a body. Baselines live beside the workspace's flows, so the
    // server needs to know which workspace before it can find them.
    function _flowsWsScope() {
        var wsId = (typeof activeWorkspaceId === 'string' && activeWorkspaceId) ? activeWorkspaceId : '';
        var ws = (typeof activeWorkspace === 'function') ? activeWorkspace() : null;
        return {
            workspaceId: wsId,
            storageRoot: (ws && ws.storageRoot) ? ws.storageRoot : null
        };
    }

    /**
     * #171 — ask the server how this step's response compares with its
     * baseline, and hang the answer on the run result.
     *
     * The comparison is the server's because it has to be the CLI's: a diff
     * written in JavaScript would drift, and the drift would read as a
     * workbench saying a snapshot holds while CI says it does not. The
     * browser cannot reach __snapshots__/ anyway.
     */
    async function evaluateSnapshot(flowId, node, result) {
        if (!node.snapshot || node.snapshot.enabled === false) return;
        if (!result || result.error || !result.response) return;

        var scope = _flowsWsScope();
        // Without a workspace there is no file to sit beside. Said on the
        // result rather than silently skipped, because a snapshot that is
        // quietly not being checked is worse than one that says it cannot be.
        if (!scope.workspaceId) {
            result.snapshot = { unavailable: t('flows.snapshotNeedsWorkspace') };
            return;
        }

        try {
            var resp = await fetch(config.prefix + '/api/flows/snapshot/compare', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    workspaceId: scope.workspaceId,
                    storageRoot: scope.storageRoot,
                    flowId: flowId,
                    stepId: node.id,
                    actual: bodyTextOf(result.response),
                    mode: node.snapshot.mode || 'exact',
                    ignore: node.snapshot.ignore || []
                })
            });
            var data = await resp.json();
            if (!resp.ok) {
                result.snapshot = { unavailable: data && data.error ? data.error : t('flows.snapshotFailed') };
                return;
            }
            result.snapshot = data;
            // Drift fails the step, the same way it fails a CLI run. A
            // snapshot that only colours a panel is not a test.
            if (data.captured && data.diffs && data.diffs.length > 0) {
                result.pass = false;
            }
        } catch (e) {
            result.snapshot = { unavailable: e.message };
        }
    }

    /** Make this step's response its new baseline (#171). */
    async function approveSnapshot(flowId, node) {
        var result = flowRunResults[node.id];
        if (!result || !result.response) return;
        var scope = _flowsWsScope();
        if (!scope.workspaceId) return;

        try {
            var resp = await fetch(config.prefix + '/api/flows/snapshot/approve', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    workspaceId: scope.workspaceId,
                    storageRoot: scope.storageRoot,
                    flowId: flowId,
                    stepId: node.id,
                    actual: bodyTextOf(result.response)
                })
            });
            var data = await resp.json();
            if (!resp.ok) {
                result.snapshot = { unavailable: data && data.error ? data.error : t('flows.snapshotFailed') };
            } else {
                // The file is named because it lands in the person's commit.
                result.snapshot = { captured: true, diffs: [], file: data.file, justApproved: true };
                result.pass = true;
            }
        } catch (e) {
            result.snapshot = { unavailable: e.message };
        }
        render();
    }

    /** The response body as the text a baseline is made of. */
    function bodyTextOf(response) {
        if (response === null || response === undefined) return '';
        if (typeof response === 'string') return response;
        try { return JSON.stringify(response); } catch { return String(response); }
    }

    var _flowsDiskSyncTimer = null;
    function scheduleFlowsDiskSync() {
        if (_flowsDiskSyncTimer) clearTimeout(_flowsDiskSyncTimer);
        _flowsDiskSyncTimer = setTimeout(function () {
            _flowsDiskSyncTimer = null;
            try {
                fetch(config.prefix + '/api/flows' + _flowsWsQuery(), {
                    method: 'PUT',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ flows: flowsList })
                }).catch(function () { /* offline — the browser copy still holds */ });
            } catch { /* fetch threw synchronously */ }
        }, 400);
    }

    function loadFlowsFromDisk() {
        return fetch(config.prefix + '/api/flows' + _flowsWsQuery())
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                var fromDisk = (data && Array.isArray(data.flows)) ? data.flows : null;
                var local = loadFlows();

                // "Never saved" is not "saved empty", and the server cannot
                // tell them apart — it only sees a missing file. The decision
                // belongs here, where the local copy is also in hand. This is
                // the lesson #612 cost the collections: without it, a
                // workspace lost its flows on the next boot to an empty disk
                // answer.
                if (fromDisk && (fromDisk.length > 0 || local.length === 0)) {
                    flowsList = fromDisk;
                    for (var i = 0; i < flowsList.length; i++) migrateNodes(flowsList[i].nodes);
                    try { localStorage.setItem(wsKey(FLOWS_KEY), JSON.stringify(flowsList)); } catch {}
                } else {
                    flowsList = local;
                    // Lift whatever the browser was holding, once, so the two
                    // sides agree from here on instead of re-running this
                    // branch every boot.
                    if (local.length > 0) scheduleFlowsDiskSync();
                }
            })
            .catch(function () { flowsList = loadFlows(); });
    }

    function createFlow(name) {
        var flow = {
            id: 'flow_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6),
            name: name || 'New Flow',
            nodes: [],
            createdAt: Date.now()
        };
        flowsList.push(flow);
        persistFlows();
        // Mirror the recording-create / collection-create undo pattern —
        // toast the create so the operator gets immediate confirmation
        // + a 4 s Undo button. logAction joins the workbench-wide action
        // log so Ctrl/Cmd+Z / the Activity drawer surface 'Created flow
        // "<name>"' after the toast expires. undoSpec stores the full
        // flow doc so the resolver can re-create it after reload (the
        // in-session closure resolves to the same delete-from-list).
        if (typeof toast === 'function') {
            var snapshot = JSON.parse(JSON.stringify(flow));
            var _flowName = flow.name || 'unnamed';
            toast(t('flows.created', { name: _flowName }), 'info', {
                undo: function () {
                    deleteFlow(snapshot.id);
                    render();
                },
                logAction: {
                    kind: 'flow-create',
                    rail: 'flows',
                    titleKey: 'actionLog.flowCreated',
                    titleParams: { name: _flowName },
                    undoSpec: { flow: snapshot },
                    redo: function () {
                        if (flowsList.find(function (f) { return f.id === snapshot.id; })) return;
                        flowsList.push(JSON.parse(JSON.stringify(snapshot)));
                        persistFlows();
                        render();
                    }
                }
            });
        }
        return flow;
    }

    function duplicateFlow(id) {
        var src = flowsList.find(function (f) { return f.id === id; });
        if (!src) return null;
        var copy = JSON.parse(JSON.stringify(src));
        copy.id = 'flow_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
        copy.name = src.name + ' (Copy)';
        copy.createdAt = Date.now();
        reassignNodeIds(copy.nodes);
        flowsList.push(copy);
        persistFlows();
        return copy;
    }

    function reassignNodeIds(nodes) {
        if (!nodes) return;
        for (var i = 0; i < nodes.length; i++) {
            nodes[i].id = 'node_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6) + i;
            if (nodes[i].trueBranch) reassignNodeIds(nodes[i].trueBranch);
            if (nodes[i].falseBranch) reassignNodeIds(nodes[i].falseBranch);
            if (nodes[i].body) reassignNodeIds(nodes[i].body);
        }
    }

    function deleteFlow(id) {
        flowsList = flowsList.filter(function (f) { return f.id !== id; });
        if (flowEditorSelectedId === id) flowEditorSelectedId = null;
        persistFlows();
    }

    function addNodeToFlow(flowId, node, targetArray) {
        var arr = targetArray;
        if (!arr) {
            var flow = flowsList.find(function (f) { return f.id === flowId; });
            if (!flow) return;
            arr = flow.nodes;
        }
        node.id = 'node_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
        if (node.type === 'condition') {
            if (!node.trueBranch) node.trueBranch = [];
            if (!node.falseBranch) node.falseBranch = [];
        }
        if (node.type === 'loop') {
            if (!node.body) node.body = [];
        }
        arr.push(node);
        persistFlows();
    }

    function findAndRemoveNode(nodes, nodeId) {
        for (var i = 0; i < nodes.length; i++) {
            if (nodes[i].id === nodeId) {
                nodes.splice(i, 1);
                return true;
            }
            if (nodes[i].trueBranch && findAndRemoveNode(nodes[i].trueBranch, nodeId)) return true;
            if (nodes[i].falseBranch && findAndRemoveNode(nodes[i].falseBranch, nodeId)) return true;
            if (nodes[i].body && findAndRemoveNode(nodes[i].body, nodeId)) return true;
        }
        return false;
    }

    function removeNodeFromFlow(flowId, nodeId) {
        var flow = flowsList.find(function (f) { return f.id === flowId; });
        if (!flow) return;
        findAndRemoveNode(flow.nodes, nodeId);
        if (flowExpandedNodeId === nodeId) flowExpandedNodeId = null;
        if (flowResultExpandedNodeId === nodeId) flowResultExpandedNodeId = null;
        persistFlows();
    }

    function moveNodeInArray(arr, fromIdx, toIdx) {
        if (!arr || fromIdx < 0 || toIdx < 0 || fromIdx >= arr.length || toIdx >= arr.length) return;
        var node = arr.splice(fromIdx, 1)[0];
        arr.splice(toIdx, 0, node);
    }

    function moveNodeInFlow(flowId, fromIdx, toIdx) {
        var flow = flowsList.find(function (f) { return f.id === flowId; });
        if (!flow) return;
        moveNodeInArray(flow.nodes, fromIdx, toIdx);
        persistFlows();
    }

    function duplicateNode(flowId, nodeId) {
        var flow = flowsList.find(function (f) { return f.id === flowId; });
        if (!flow) return;
        duplicateNodeInArray(flow.nodes, nodeId);
        persistFlows();
    }

    function duplicateNodeInArray(arr, nodeId) {
        for (var i = 0; i < arr.length; i++) {
            if (arr[i].id === nodeId) {
                var copy = JSON.parse(JSON.stringify(arr[i]));
                reassignNodeIds([copy]);
                arr.splice(i + 1, 0, copy);
                return true;
            }
            if (arr[i].trueBranch && duplicateNodeInArray(arr[i].trueBranch, nodeId)) return true;
            if (arr[i].falseBranch && duplicateNodeInArray(arr[i].falseBranch, nodeId)) return true;
            if (arr[i].body && duplicateNodeInArray(arr[i].body, nodeId)) return true;
        }
        return false;
    }

    // Count all nodes recursively (for sidebar badge)
    function countNodes(nodes) {
        var c = 0;
        if (!nodes) return 0;
        for (var i = 0; i < nodes.length; i++) {
            c++;
            if (nodes[i].trueBranch) c += countNodes(nodes[i].trueBranch);
            if (nodes[i].falseBranch) c += countNodes(nodes[i].falseBranch);
            if (nodes[i].body) c += countNodes(nodes[i].body);
        }
        return c;
    }

    // ---- Import / Export ----
    function exportFlow(id) {
        var flow = flowsList.find(function (f) { return f.id === id; });
        if (!flow) return;
        var json = JSON.stringify(flow, null, 2);
        var blob = new Blob([json], { type: 'application/json' });
        var a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = (flow.name || 'flow').replace(/[^a-zA-Z0-9_-]/g, '_') + '.bwf';
        a.click();
        URL.revokeObjectURL(a.href);
    }

    function importFlow() {
        var input = document.createElement('input');
        input.type = 'file';
        input.accept = '.bwf,.json';
        input.onchange = function () {
            if (!input.files || !input.files[0]) return;
            var reader = new FileReader();
            reader.onload = function () {
                try {
                    var data = JSON.parse(reader.result);
                    if (!data.nodes || !Array.isArray(data.nodes)) {
                        toast(t('flows.invalidFile'), 'error');
                        return;
                    }
                    data.id = 'flow_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
                    data.name = (data.name || 'Imported Flow') + ' (imported)';
                    data.createdAt = Date.now();
                    reassignNodeIds(data.nodes);
                    migrateNodes(data.nodes);
                    flowsList.push(data);
                    persistFlows();
                    flowEditorSelectedId = data.id;
                    render();
                } catch (e) {
                    toast(t('flows.importFailed', {
    error: e && e.message ? e.message : t('flows.unknownError')
}), 'error');
                }
            };
            reader.readAsText(input.files[0]);
        };
        input.click();
    }

    // ---- Flow Runner (Phase 2 — recursive, branch-aware) ----
    async function runFlow(id) {
        var flow = flowsList.find(function (f) { return f.id === id; });
        if (!flow || flow.nodes.length === 0) return;

        flowRunResults = {};
        flowRunActiveNodeId = null;
        flowRunStatus = 'running';
        flowRunFlowId = id;
        flowVars = {};        // reset per-run vars; the Watch-Panel reflects this
        flowCapturedBag = {}; // #1058 - ctx.vars.captured starts empty each run
        // #1111 - ctx.vars.collection: kept with the flow, across runs.
        if (!flow.vars || typeof flow.vars !== 'object') flow.vars = {};
        flowCollectionVars = flow.vars;
        render();

        try {
            await runNodeList(flow.nodes);
        } catch (e) {
            // Fatal runner error
        }

        flowRunActiveNodeId = null;
        flowRunStatus = 'done';
        render();
    }

    async function runNodeList(nodes) {
        for (var i = 0; i < nodes.length; i++) {
            if (flowRunStatus !== 'running') return;
            await runSingleNode(nodes[i]);
        }
    }

    async function runSingleNode(node) {
        if (flowRunStatus !== 'running') return;
        flowRunActiveNodeId = node.id;
        render();

        try {
            if (node.type === 'request') {
                var t0 = performance.now();
                var result = node.data
                    ? await executeDataDrivenRequest(node)
                    : await executeFlowRequest(node);
                result.durationMs = Math.round(performance.now() - t0);
                await evaluateSnapshot(flowRunFlowId, node, result);
                flowRunResults[node.id] = result;
                if (result.response) captureResponse(result.response);

            } else if (node.type === 'delay') {
                await new Promise(function (resolve) {
                    setTimeout(resolve, (node.delayMs || 1000));
                });
                flowRunResults[node.id] = {
    pass: true, status: t('flows.statusDelayed', { ms: node.delayMs || 1000 })
};

            } else if (node.type === 'condition') {
                var condResult = evaluateCondition(node);
                flowRunResults[node.id] = {
                    pass: condResult,
                    status: condResult ? t('flows.statusTrueBranch') : t('flows.statusFalseBranch'),
                    branch: condResult ? 'true' : 'false'
                };
                // Execute the matching branch
                var branch = condResult ? (node.trueBranch || []) : (node.falseBranch || []);
                if (branch.length > 0) {
                    await runNodeList(branch);
                }

            } else if (node.type === 'variable') {
                var val = resolveResponseVar(node.path || '');
                if (val !== null && node.varName) {
                    // Write into the per-run var store so substituteVars
                    // can resolve ${varName} from any later node.
                    flowVars[node.varName] = val;
                    flowRunResults[node.id] = {
    pass: true,
    status: t('flows.statusSet', {
        name: node.varName, value: truncateForDisplay(val)
    })
};
                } else if (!node.varName) {
                    flowRunResults[node.id] = { pass: false, status: t('flows.varNameEmpty') };
                } else {
                    flowRunResults[node.id] = {
    pass: false, status: t('flows.statusPathNotFound', { path: node.path })
};
                }

            } else if (node.type === 'replay') {
                // #1051 - play a recording back into a system.
                flowRunResults[node.id] = await executeFlowReplay(node);

            } else if (node.type === 'loop') {
                var loopType = node.loopType || 'count';
                if (loopType === 'foreach') {
                    // Foreach: walk the source JSONPath against the last
                    // response (or a previously-stored object var), iterate
                    // each entry as ${itemVar}. Bulk-API / batch-import
                    // pattern — "for each user in users[] do this request".
                    var sourceArr = resolveForeachSource(node.loopSource || '');
                    if (!Array.isArray(sourceArr)) {
                        flowRunResults[node.id] = {
    pass: false,
    status: t('flows.statusNotAnArray', {
        source: node.loopSource || t('flows.empty')
    })
};
                    } else {
                        var itemVar = (node.loopItemVar || 'item').trim();
                        var iterations = 0;
                        for (var fi = 0; fi < sourceArr.length; fi++) {
                            if (flowRunStatus !== 'running') break;
                            iterations++;
                            // Bind the item AND a parallel ${itemVar_index}
                            // so loops over [a,b,c] can also reference position.
                            flowVars[itemVar] = typeof sourceArr[fi] === 'object'
                                ? JSON.stringify(sourceArr[fi])
                                : String(sourceArr[fi]);
                            flowVars[itemVar + '_index'] = String(fi);
                            flowRunResults[node.id] = {
    pass: true,
    status: t('flows.statusIterationItem', {
        n: iterations,
        total: sourceArr.length,
        variable: '{{' + itemVar + '}}',
        value: truncateForDisplay(flowVars[itemVar])
    }),
    iteration: iterations
};
                            render();
                            if (node.body && node.body.length > 0) {
                                await runNodeList(node.body);
                            }
                        }
                        // Clean up the per-iteration bindings so a downstream
                        // node doesn't accidentally pick up the last value.
                        delete flowVars[itemVar];
                        delete flowVars[itemVar + '_index'];
                        flowRunResults[node.id] = {
    pass: true,
    // #688 - one message, two shapes.
    status: t(iterations === 1
        ? 'flows.statusDoneForeachOne' : 'flows.statusDoneForeachMany',
        { count: iterations }),
    iteration: iterations
};
                    }
                } else {
                    var maxIter = loopType === 'count' ? (node.loopCount || 1) : 100;
                    var iterations = 0;
                    for (var li = 0; li < maxIter; li++) {
                        if (flowRunStatus !== 'running') break;
                        iterations++;
                        flowRunResults[node.id] = {
    pass: true,
    status: t('flows.statusIteration', { n: iterations, total: maxIter }),
    iteration: iterations
};
                        render();
                        if (node.body && node.body.length > 0) {
                            await runNodeList(node.body);
                        }
                        // For while-loops, check condition after each iteration
                        if (loopType === 'while') {
                            var loopCond = evaluateCondition(node);
                            if (!loopCond) break;
                        }
                    }
                    flowRunResults[node.id] = {
    pass: true,
    // #688 - one message, two shapes.
    status: t(iterations === 1 ? 'flows.statusDoneOne' : 'flows.statusDoneMany',
        { count: iterations }),
    iteration: iterations
};
                }
            }
        } catch (e) {
            flowRunResults[node.id] = { pass: false, status: t('flows.statusError'), error: e.message };
        }
        render();
    }

    /**
     * #174 — run a parameterised step once per row.
     *
     * The step's `data` block was authored in the workbench and read only
     * by `bowire test`: in the browser it was ignored, so a parameterised
     * step ran once with its `{{placeholders}}` unresolved and reported a
     * single result that looked like a pass. Rows come from the server so
     * there is one definition of what a row is — the generator's
     * arithmetic, the label column, the row ceiling — rather than a second
     * one here that drifts from the runner CI uses.
     *
     * A row's columns win over the run's vars for the duration of that
     * row, which is the precedence `bowire test` documents, and the
     * previous values are put back afterwards so row N+1 does not inherit
     * row N.
     */
    async function executeDataDrivenRequest(node) {
        var rows;
        try {
            var resp = await fetch(config.prefix + '/api/flows/data/expand', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(node.data),
            });
            var payload = await resp.json();
            if (!resp.ok || payload.error) {
                return { pass: false, status: t('flows.dataRowsExpandFailed'), error: payload.error || String(resp.status) };
            }
            rows = payload.rows || [];
        } catch (e) {
            return { pass: false, status: t('flows.dataRowsExpandFailed'), error: String(e && e.message ? e.message : e) };
        }

        var results = [];
        for (var i = 0; i < rows.length; i++) {
            if (flowRunStatus !== 'running') break;
            var row = rows[i];
            var restore = {};
            var columns = row.values || {};
            for (var key in columns) {
                if (!Object.prototype.hasOwnProperty.call(columns, key)) continue;
                restore[key] = Object.prototype.hasOwnProperty.call(flowVars, key) ? flowVars[key] : undefined;
                flowVars[key] = columns[key];
            }
            try {
                var one = await executeFlowRequest(node);
                one.label = row.label;
                results.push(one);
            } finally {
                for (var back in restore) {
                    if (!Object.prototype.hasOwnProperty.call(restore, back)) continue;
                    if (restore[back] === undefined) delete flowVars[back];
                    else flowVars[back] = restore[back];
                }
            }
        }

        var passed = results.filter(function (r) { return r.pass; }).length;
        var last = results.length > 0 ? results[results.length - 1] : null;
        return {
            pass: results.length > 0 && passed === results.length,
            status: t('flows.dataRowsPassed', { passed: passed, total: results.length }),
            rows: results,
            rowsPassed: passed,
            rowsTotal: results.length,
            // The last row's body is what the response viewer shows and
            // what a downstream extract reads — the same thing a
            // non-parameterised step would have left behind.
            response: last ? last.response : undefined,
            error: last ? last.error : undefined,
        };
    }

    // #1058 - a request step's script editor, as the Scripts tab shows one:
    // the protocol's example as placeholder, its hint, and the lint warnings
    // for members the protocol's ctx does not have.
    function renderStepScriptEditor(node, phase) {
        var key = phase === 'pre' ? 'preScript' : 'postScript';
        var shape = (typeof detectScriptProtocolShape === 'function')
            ? detectScriptProtocolShape(node.protocol || '', node.protocol || '') : 'rest';
        var row = el('div', { className: 'bowire-flow-field bowire-flow-step-script bowire-flow-step-script-' + phase });
        row.appendChild(el('label', { className: 'bowire-flow-field-label',
            textContent: t(phase === 'pre' ? 'main.script.pre' : 'main.script.post') }));
        if (typeof _scriptHintFor === 'function') {
            row.appendChild(el('div', { className: 'bowire-script-hint', textContent: _scriptHintFor(shape, phase) }));
        }
        var warnings = el('div', { className: 'bowire-script-warnings' });
        function lint(source) {
            warnings.innerHTML = '';
            if (typeof lintScriptForShape !== 'function') return;
            lintScriptForShape(source || '', shape).forEach(function (w) {
                warnings.appendChild(el('div', { className: 'bowire-script-warning', textContent: w.member + ' \u2014 ' + w.hint }));
            });
        }
        var area = el('textarea', {
            className: 'bowire-script-editor bowire-flow-step-script-editor',
            placeholder: typeof _scriptExampleFor === 'function' ? _scriptExampleFor(shape, phase) : '',
            value: node[key] || '',
            spellcheck: 'false',
            rows: '5',
            onInput: function (e) {
                node[key] = e.target.value;
                lint(e.target.value);
                persistFlows();
            }
        });
        row.appendChild(area);
        row.appendChild(warnings);
        lint(node[key]);
        return row;
    }

    // #1058 - the values a run's step scripts share (ctx.vars.captured),
    // reset when a run starts.
    var flowCapturedBag = {};
    // #1111 - the running flow's ctx.vars.collection (flow.vars), saved with
    // the flow after a step whose script ran.
    var flowCollectionVars = {};

    function stepHasScript(node) {
        return !!((node.preScript && String(node.preScript).trim()) || (node.postScript && String(node.postScript).trim()));
    }

    // ctx.env over the flow's environment: the active environment with the
    // run's variables on top. What a script sets there, the later steps see.
    function stepScriptEnv() {
        var env = Object.assign({}, (typeof getMergedVars === 'function') ? getMergedVars() : {});
        Object.keys(flowVars).forEach(function (k) { env[k] = String(flowVars[k]); });
        return env;
    }

    function stepScriptFailure(phase, message, durationMs, response) {
        return {
            pass: false,
            status: phase === 'pre' ? 'ScriptFailed' : 'ScriptAssertFailed',  // i18n-exempt: a step status, as the replay's
            durationMs: durationMs || 0,
            response: response,
            error: t(phase === 'pre' ? 'flows.preScriptFailed' : 'flows.postScriptFailed', { message: message })
        };
    }

    function executeFlowRequest(node) {
        // A step with a script waits for the script sandbox once; without
        // it, the step fails saying so rather than going out unscripted.
        if (stepHasScript(node) && typeof ensureScriptSandbox === 'function' && !node.__sandboxAwaited) {
            return ensureScriptSandbox().catch(function () { return null; }).then(function () {
                node.__sandboxAwaited = true;
                try { return executeFlowRequest(node); } finally { delete node.__sandboxAwaited; }
            });
        }
        var shape = (typeof detectScriptProtocolShape === 'function')
            ? detectScriptProtocolShape(node.protocol || '', node.protocol || '') : 'rest';
        var scriptRequest = { body: substituteVars(node.body || '{}'), headers: {}, query: {},
            method: node.method || '', url: node.serverUrl || '' };
        var onEnvSet = function (k, v) { flowVars[k] = v; };
        // #1111 - ctx.vars.request lives from this step's pre-request to its
        // post-response script.
        var requestVars = {};
        var hasPre = !!(node.preScript && String(node.preScript).trim());
        if (hasPre && typeof runSandboxedPreScript !== 'function') {
            return Promise.resolve(stepScriptFailure('pre', t('flows.scriptsUnavailable')));
        }
        var preRun = hasPre
            ? runSandboxedPreScript({
                source: node.preScript, protocolShape: shape, service: node.service, method: node.method,
                request: scriptRequest, env: stepScriptEnv(), onEnvSet: onEnvSet, captured: flowCapturedBag,
                requestVars: requestVars, collectionVars: flowCollectionVars
            })
            : Promise.resolve(null);
        return preRun.then(function (pre) {
        if (pre) persistFlows();
        if (pre && !pre.ok) return stepScriptFailure('pre', pre.error);
        var messages = [scriptRequest.body];
        var metadata = scriptRequest.headers && Object.keys(scriptRequest.headers).length > 0 ? scriptRequest.headers : null;
        // #1050 - the stream the step expects frames on is subscribed first,
        // so a frame the call causes is not missed.
        var streamOpen = (node.stream && node.stream.method) ? openFlowStream(node) : Promise.resolve(null);
        return streamOpen.then(function (watch) {
            if (watch && watch.row) {
                return { pass: false, status: t('flows.streamFailedStatus'), durationMs: 0, response: null,
                    error: watch.row.detail, assertions: [watch.row] };
            }
            return invokeStep(messages, metadata).then(function (res) {
                if (!watch) return res;
                return awaitFlowStream(node, watch.id).then(function (row) {
                    var rows = (res.assertions || []).concat([row]);
                    var passed = rows.filter(function (a) { return a.pass; }).length;
                    return Object.assign({}, res, {
                        pass: res.pass && row.pass,
                        status: String(res.status || '').split(' \u00B7 ')[0] + ' \u00B7 ' + passed + '/' + rows.length + ' assertions',
                        assertions: rows
                    });
                });
            }, function (err) {
                if (watch) dropFlowStream(watch.id);
                throw err;
            });
        });
        });

        function invokeStep(messages, metadata) {
        var url = config.prefix + '/api/invoke'
            + (node.serverUrl ? '?serverUrl=' + encodeURIComponent(node.serverUrl) : '');
        return fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                service: node.service,
                method: node.method,
                messages: messages,
                metadata: metadata,
                protocol: node.protocol || null
            })
        }).then(function (resp) {
            return resp.json().then(function (json) {
                var baseStatus = json.status || (resp.ok ? 'OK' : 'Error');  // i18n-exempt: the protocol status the server reported, shown beside its own code
                var baseOk = resp.ok && !json.title;
                var errorTitle = json.title || null;
                // v2.2 — response headers come back on json.metadata (server-
                // side IBowireProtocol convention). Surface them on the
                // envelope so kind=header expectations can resolve.
                var headerMap = (json.metadata && typeof json.metadata === 'object') ? json.metadata : {};
                var envelope = {
                    status: baseStatus,
                    durationMs: json.duration_ms || 0,
                    error: errorTitle,
                    response: tryParseAsJson(json.response),
                    headers: headerMap,
                };
                if (node.postScript && String(node.postScript).trim()) {
                    if (typeof runSandboxedPostScript !== 'function') {
                        return stepScriptFailure('post', t('flows.scriptsUnavailable'), json.duration_ms, json.response);
                    }
                    return runSandboxedPostScript({
                        source: node.postScript, protocolShape: shape, service: node.service, method: node.method,
                        request: { body: messages[0], headers: metadata || {}, query: {} },
                        response: { body: envelope.response, status: baseStatus, durationMs: json.duration_ms || 0, headers: headerMap },
                        env: stepScriptEnv(), onEnvSet: onEnvSet, captured: flowCapturedBag,
                        requestVars: requestVars, collectionVars: flowCollectionVars
                    }).then(function (post) {
                        persistFlows();
                        if (!post.ok) return stepScriptFailure('post', post.error, json.duration_ms, json.response);
                        return finishStep(json, envelope, baseOk, baseStatus, errorTitle, messages);
                    });
                }
                return finishStep(json, envelope, baseOk, baseStatus, errorTitle, messages);
            });
        });
        }

        // The step's expectations and its MCP App, once its scripts ran.
        function finishStep(json, envelope, baseOk, baseStatus, errorTitle, messages) {
                var assertionResults = evaluateAssertions(node.assertions || [], envelope);
                if (node.app && baseOk) {
                    var parsedArgs = {};
                    try { parsedArgs = JSON.parse(messages[0] || '{}'); } catch (_) { parsedArgs = {}; }
                    var parsedResult = {};
                    try { parsedResult = typeof json.response === 'string' ? JSON.parse(json.response) : (json.response || {}); } catch (_) { parsedResult = {}; }
                    return runFlowApp(node, parsedArgs, parsedResult).then(function (row) {
                        var rows = assertionResults.concat([row]);
                        var ok = rows.every(function (a) { return a.pass; });
                        return {
                            pass: baseOk && ok,
                            status: baseStatus + ' \u00B7 ' + rows.filter(function (a) { return a.pass; }).length + '/' + rows.length + ' assertions',
                            durationMs: json.duration_ms || 0,
                            response: json.response,
                            error: errorTitle,
                            assertions: rows,
                        };
                    });
                }
                var allAssertionsPassed = assertionResults.every(function (a) { return a.pass; });
                return {
                    pass: baseOk && allAssertionsPassed,
                    status: assertionResults.length === 0
                        ? baseStatus
                        : baseStatus + ' · ' + assertionResults.filter(function (a) { return a.pass; }).length + '/' + assertionResults.length + ' assertions',
                    durationMs: json.duration_ms || 0,
                    response: json.response,
                    error: errorTitle,
                    assertions: assertionResults,
                };
        }
    }

    /**
     * Resolve an assertion path against the request-envelope
     * { status, durationMs, error, response, headers }. Forms:
     *   `$.field` or `$` — alias for `response.field` / response root.
     *                       90% of assertions target the body, so this
     *                       is the ergonomic shortcut.
     *   `response.foo` / `status` / `durationMs` — explicit envelope key.
     *   `header:content-type` — case-insensitive response-header lookup.
     *                            v2.2 (#test-pillar foundation) added.
     *   `field` — plain dotted path against the body (no $-anchor).
     */
    function resolveAssertionPath(envelope, path) {
        if (envelope == null) return undefined;
        var trimmed = path == null ? '' : String(path).trim();
        if (trimmed === '' || trimmed === '$') return envelope.response;
        // v2.2 header lookup. Case-insensitive — the wire spec lets
        // servers respond with arbitrary casing.
        if (trimmed.toLowerCase().indexOf('header:') === 0) {
            var headerName = trimmed.substring('header:'.length).toLowerCase();
            if (envelope.headers && typeof envelope.headers === 'object') {
                for (var hk in envelope.headers) {
                    if (Object.prototype.hasOwnProperty.call(envelope.headers, hk)
                        && hk.toLowerCase() === headerName) {
                        return envelope.headers[hk];
                    }
                }
            }
            return undefined;
        }
        if (trimmed.indexOf('$.') === 0) {
            return walkJsonPath(envelope.response, trimmed.substring(2));
        }
        if (trimmed === 'response') return envelope.response;
        // Top-level envelope keys go through directly; everything
        // else is treated as a body-relative path.
        if (trimmed.indexOf('.') === -1 && Object.prototype.hasOwnProperty.call(envelope, trimmed)) {
            return envelope[trimmed];
        }
        if (trimmed.indexOf('response.') === 0) {
            return walkJsonPath(envelope.response, trimmed.substring('response.'.length));
        }
        return walkJsonPath(envelope.response, trimmed);
    }

    /**
     * Drive an array of {path, op, value} assertions against a
     * parsed response object. Returns one row per assertion with
     * pass/fail + a human-readable detail string for the result
     * viewer. The op vocabulary matches Condition-nodes so users
     * don't have to learn a second predicate language.
     *
     * v2.2 (#test-pillar foundation) — `kind`-aware: when a `kind`
     * field is present on the assertion, it overrides path resolution
     * (kind=status → status; kind=header → header:<target>; kind=
     * body-path → $.<target>; kind=body-text → response; kind=latency
     * → durationMs). Also adds gte/lte/regex operators so the v2.2 C#
     * evaluator (FlowExpectationEvaluator) and the in-browser runner
     * stay in lock-step.
     */
    function evaluateAssertions(assertions, envelope) {
        if (!Array.isArray(assertions) || assertions.length === 0) return [];
        return assertions.map(function (a) {
            var resolved = resolveExpectation(a, envelope);
            var actual = resolved.actual;
            var op = a.op || 'eq';
            var expected = a.value;
            var pass = applyOperator(op, actual, expected);
            return {
                path: resolved.displayPath,
                op: op,
                kind: a.kind || null,
                expected: expected,
                actual: actual === undefined ? null : (typeof actual === 'object' ? JSON.stringify(actual) : String(actual)),
                pass: pass,
            };
        });
    }

    /**
     * Resolve a v2.2 expectation (kind-aware) OR a v2.1 tuple
     * ({path, op, value}) against the envelope. Returns
     * { actual, displayPath } so the result viewer can show the
     * effective path (e.g. "header:Content-Type") even when the
     * editor stored only a kind+target pair.
     */
    function resolveExpectation(a, envelope) {
        if (a && a.kind) {
            switch (a.kind) {
                case 'status':
                    return { actual: envelope.status, displayPath: 'status' };
                case 'latency':
                    return { actual: envelope.durationMs, displayPath: 'durationMs' };
                case 'header':
                    var hpath = 'header:' + (a.target || '');
                    return { actual: resolveAssertionPath(envelope, hpath), displayPath: hpath };
                case 'body-text':
                    return { actual: envelope.response, displayPath: 'response' };
                case 'body-path':
                default:
                    var bpath = a.target || a.path || '$';
                    return { actual: resolveAssertionPath(envelope, bpath), displayPath: bpath };
            }
        }
        var legacyPath = a.path || '$';
        return { actual: resolveAssertionPath(envelope, legacyPath), displayPath: legacyPath };
    }

    function applyOperator(op, actual, expected) {
        if (op === 'exists') return actual !== undefined && actual !== null;
        if (op === 'missing' || op === 'not-exists') return actual === undefined || actual === null;
        if (op === 'eq' || op === 'equals') return String(actual) === String(expected);
        if (op === 'neq' || op === 'not-equals' || op === 'ne') return String(actual) !== String(expected);
        if (op === 'gt') return Number(actual) > Number(expected);
        if (op === 'gte') return Number(actual) >= Number(expected);
        if (op === 'lt') return Number(actual) < Number(expected);
        if (op === 'lte') return Number(actual) <= Number(expected);
        if (op === 'contains') return String(actual == null ? '' : actual).indexOf(String(expected == null ? '' : expected)) !== -1;
        if (op === 'regex' || op === 'matches') {
            try {
                return new RegExp(String(expected == null ? '' : expected)).test(String(actual == null ? '' : actual));
            } catch { return false; }
        }
        return false;
    }

    /**
     * Resolve the Foreach loop's source — a JSONPath into the last
     * response (or a previously-bound array variable). Accepts:
     *   $.users       — array nested in the captured response
     *   $             — whole response (when it IS an array)
     *   myArray       — a ${myArray} bound via Variable / Foreach
     */
    function resolveForeachSource(path) {
        var trimmed = (path || '').trim();
        if (!trimmed) return null;
        if (trimmed === '$' || trimmed.indexOf('$.') === 0 || trimmed.charAt(0) === '$') {
            var inner = trimmed === '$' ? '' : (trimmed.indexOf('$.') === 0 ? trimmed.substring(2) : trimmed.substring(1));
            return walkJsonPath(lastResponseJson, inner);
        }
        // Try as a flow-var name — Variable-node may have captured
        // an array into ${name} via JSON.stringify; parse it back.
        if (Object.prototype.hasOwnProperty.call(flowVars, trimmed)) {
            var stored = flowVars[trimmed];
            try { return JSON.parse(stored); } catch { return null; }
        }
        return null;
    }

    /**
     * Project a recording (recordingsList entry) into a fresh flow with
     * one Request node per step. The Tier-3 + Recording-tab synergy:
     * captured traffic flows into the workbench's recording store via
     * the proxy's "Send to recording" action, then one click turns it
     * into an editable + replayable flow with inline assertions on the
     * recorded status. Returns the new flow's id.
     */
    function convertRecordingToFlow(recordingId) {
        if (typeof recordingsList === 'undefined' || !Array.isArray(recordingsList)) return null;
        var rec = recordingsList.find(function (r) { return r.id === recordingId; });
        if (!rec || !Array.isArray(rec.steps) || rec.steps.length === 0) return null;

        var flow = createFlow(rec.name + ' (flow)');
        for (var i = 0; i < rec.steps.length; i++) {
            var step = rec.steps[i];
            // The recorded `status` becomes the default assertion so
            // replaying the flow surfaces drift from the captured shape.
            var node = {
                type: 'request',
                protocol: step.protocol || (protocols.length > 0 ? protocols[0].id : 'grpc'),
                service: step.service || '',
                method: step.method || '',
                serverUrl: step.serverUrl || '',
                body: step.body || '{}',
                serviceMethodMode: 'custom',  // recordings often carry services the discovery tree doesn't have yet
                assertions: step.status
                    ? [{ path: 'status', op: 'eq', value: String(step.status) }]
                    : [],
            };
            addNodeToFlow(flow.id, node);
        }
        return flow.id;
    }

    /**
     * R3a — Compose Library row → Flows transition. Walks a collection's
     * saved request items, lifts each into a Request node on a fresh
     * flow, and returns the new flow's id. Mirrors
     * convertRecordingToFlow above so the operator's mental model is
     * consistent: "this saved set of requests can become an editable
     * + replayable flow with one click". The collection's
     * expectedStatus / assertions ride through onto the node so a
     * replay surfaces drift the same way Recordings → Flows does.
     */
    function convertCollectionToFlow(collectionId) {
        if (typeof collectionsList === 'undefined' || !Array.isArray(collectionsList)) return null;
        var col = collectionsList.find(function (c) { return c.id === collectionId; });
        if (!col || !Array.isArray(col.items) || col.items.length === 0) return null;

        var flow = createFlow(col.name + ' (flow)');
        for (var i = 0; i < col.items.length; i++) {
            var item = col.items[i];
            if (!item) continue;
            var asserts = Array.isArray(item.assertions) ? item.assertions.slice() : [];
            if (item.expectedStatus && !asserts.some(function (a) { return a && a.path === 'status' && a.op === 'eq'; })) {
                asserts.push({ path: 'status', op: 'eq', value: String(item.expectedStatus) });
            }
            var node = {
                type: 'request',
                protocol: item.protocol || (typeof protocols !== 'undefined' && protocols.length > 0 ? protocols[0].id : 'rest'),
                service: item.service || '',
                method: item.method || '',
                methodType: item.methodType || 'Unary',
                serverUrl: item.serverUrl || '',
                body: item.body || '{}',
                metadata: item.metadata || {},
                serviceMethodMode: 'custom',
                assertions: asserts,
            };
            addNodeToFlow(flow.id, node);
        }
        return flow.id;
    }

    /**
     * #536 — "and now what?" seam for the response handoff. Core calls
     * this behind a `typeof addRequestToFlowPicker === 'function'`
     * probe and passes a ready-made request node; the picker itself
     * lives HERE because `flowsList` and `flowEditorSelectedId` are
     * `let`-declared in this fragment and simply do not exist as
     * bindings in a host without the Flows package.
     *
     * Exact mirror of Benchmarking's addTargetToEnvelopePicker: one
     * "New flow from this" entry, then one entry per existing flow.
     */
    function addRequestToFlowPicker(clientX, clientY, node, options) {
        options = options || {};
        if (typeof showContextMenu !== 'function') return;
        var items = [];
        items.push({
            label: t('flows.newFromThis'),
            icon: 'plus',
            onClick: function () {
                var flow = createFlow(options.name);
                if (!flow) return;
                addNodeToFlow(flow.id, JSON.parse(JSON.stringify(node)));
                flowEditorSelectedId = flow.id;
                if (options.jumpAfterCreate !== false) {
                    railMode = 'flows';
                    try { localStorage.setItem('bowire_rail_mode', 'flows'); } catch { /* ignore */ }
                    if (typeof setSidebarView === 'function') setSidebarView('flows');
                }
                // No toast here — createFlow already raises 'Created
                // flow "<name>"' with an Undo button, and a second
                // confirmation right under it just stacks.
                render();
            }
        });
        if (flowsList.length > 0) {
            items.push({ separator: true });
            flowsList.forEach(function (f) {
                var n = countNodes(f.nodes);
                items.push({
                    label: f.name,
                    icon: 'flow',
                    title: f.name + ' · ' + n + ' node' + (n === 1 ? '' : 's'),
                    meta: n + (n === 1 ? ' node' : ' nodes'),
                    onClick: function () {
                        // Deep-clone: appending the same object to two
                        // flows would alias one node across both, so
                        // editing it in one silently edits the other.
                        addNodeToFlow(f.id, JSON.parse(JSON.stringify(node)));
                        if (typeof toast === 'function') toast(t('flows.addedTo', { name: f.name }), 'success');
                        render();
                    }
                });
            });
        }
        showContextMenu(clientX, clientY, items);
    }

    function tryParseAsJson(value) {
        if (value == null) return null;
        if (typeof value !== 'string') return value;
        try { return JSON.parse(value); } catch { return value; }
    }

    function truncateForDisplay(s) {
        if (s == null) return '';
        var str = String(s);
        return str.length <= 60 ? str : str.slice(0, 57) + '…';
    }

    /*
     * #30 — flatten a flow into a linear Collection so it can run via
     * the Collection Runner (and through that, ship as a CI smoke
     * suite). Walks the flow's nodes in declaration order and lifts
     * every `request` node into a collection item carrying the same
     * service/method/body/metadata + the node's existing assertions
     * remapped onto an `expectedStatus`-style value.
     *
     * Non-request nodes (condition / loop / delay / variable) don't
     * map cleanly onto Postman-style items, so they're skipped --
     * the resulting collection runs the request sequence with
     * variable substitution but loses the conditional/loop control
     * flow. Documented in the Flows -> Collection button's title.
     *
     * Returns the new collection's id, or null when the flow has no
     * request nodes to lift.
     */
    function convertFlowToCollection(flowId) {
        if (typeof createCollection !== 'function' || typeof addToCollection !== 'function') {
            // collections.js / prologue helpers absent -- defensive guard.
            return null;
        }
        var flow = flowsList.find(function (f) { return f.id === flowId; });
        if (!flow || !Array.isArray(flow.nodes) || flow.nodes.length === 0) return null;

        var requestNodes = flow.nodes.filter(function (n) { return n && n.type === 'request'; });
        if (requestNodes.length === 0) return null;

        var col = createCollection(flow.name + ' (collection)');
        for (var i = 0; i < requestNodes.length; i++) {
            var n = requestNodes[i];
            // Lift the recorded status assertion (if any) onto the
            // simpler `expectedStatus` shape the Collection Runner
            // already understands. Other assertion kinds are
            // preserved through `assertions`.
            var statusAssert = (n.assertions || []).find(function (a) {
                return a && a.path === 'status' && a.op === 'eq';
            });
            var item = {
                protocol: n.protocol,
                service: n.service || '',
                method: n.method || '',
                methodType: n.methodType || 'Unary',
                serverUrl: n.serverUrl || '',
                body: n.body || '{}',
                metadata: n.metadata || {},
                expectedStatus: statusAssert ? statusAssert.value : null,
                assertions: (n.assertions || []).filter(function (a) {
                    return a && !(a.path === 'status' && a.op === 'eq');
                })
            };
            addToCollection(col.id, item);
        }
        return col.id;
    }

    function evaluateCondition(node) {
        if (!lastResponseJson) return false;
        if (node.conditionPath) {
            var val = walkJsonPath(lastResponseJson, node.conditionPath);
            if (node.conditionOp === 'eq') return String(val) === String(node.conditionValue);
            if (node.conditionOp === 'neq') return String(val) !== String(node.conditionValue);
            if (node.conditionOp === 'gt') return Number(val) > Number(node.conditionValue);
            if (node.conditionOp === 'lt') return Number(val) < Number(node.conditionValue);
            if (node.conditionOp === 'contains') return String(val).indexOf(String(node.conditionValue)) !== -1;
            if (node.conditionOp === 'exists') return val !== undefined && val !== null;
            return !!val;
        }
        return true;
    }

    // ---- Flow Sidebar List ----
    function renderFlowsListInto(container) {
        // Unified sidebar toolbar (#143 / sidebar-consistency pass).
        // Primary "+ New flow" replaces the old bottom-of-list
        // "New Flow" button so the affordance lands in the same
        // place every rail's primary action does.
        if (typeof renderSidebarToolbar === 'function') {
            container.appendChild(renderSidebarToolbar({
                title: t('rail.flows'),
                primary: {
                    icon: 'plus',
                    title: t('flows.new'),
                    onClick: function () {
                        var flow = createFlow();
                        flowEditorSelectedId = flow.id;
                        render();
                    }
                },
                overflow: (flowsList && flowsList.length > 0) ? [
                    {
                        label: t('flows.deleteAll'),
                        danger: true,
                        onClick: function () {
                            var n = flowsList.length;
                            bowireConfirm(
                                t('flows.deleteAllConfirm', { count: n }),
                                function () {
                                    flowsList.length = 0;
                                    flowEditorSelectedId = null;
                                    if (typeof persistFlows === 'function') persistFlows();
                                    toast(n + ' flow' + (n === 1 ? '' : 's') + ' deleted', 'success');
                                    render();
                                },
                                { title: t('flows.deleteAll'), confirmText: t('sidebar.deleteCount', { count: n }),
    danger: true }
                            );
                        }
                    }
                ] : null,
                // #362 — search + sort, shown once there's more than one
                // flow to organise (a single row needs neither).
                search: (flowsList && flowsList.length > 1) ? {
                    placeholder: t('flows.search'),
                    value: flowsSearchQuery,
                    onInput: function (v) { flowsSearchQuery = v; render(); }
                } : null,
                sort: (flowsList && flowsList.length > 1) ? {
                    title: t('flows.sort'),
                    value: flowsSortBy || 'manual',
                    // 'manual' preserves the operator's drag order (the
                    // raw flowsList order); the grip glyph telegraphs
                    // that rows are drag-reorderable in this mode.
                    options: BOWIRE_LIST_SORT_OPTIONS_WITH_MANUAL.concat(BOWIRE_LIST_SORT_OPTIONS),
                    onChange: function (v) { flowsSortBy = v; render(); }
                } : null
            }));
        }

        if (flowsList.length === 0) {
            // Empty-state copy + call-to-action live in the main pane
            // (renderFlowCanvas's empty branch). Sidebar shows a
            // single low-noise hint so the operator doesn't read
            // "No flows yet · Create flow" twice — once on the left,
            // once in the middle.
            container.appendChild(el('div', {
                className: 'bowire-pane-empty',
                style: 'padding:12px 14px',
                textContent: t('flows.noneYetPeriod')
            }));
            return;
        }

        // #362 — apply the shared filter + sort before rendering rows.
        var visibleFlows = applyListFilterSort(flowsList, {
            filter: flowsSearchQuery,
            sort: flowsSortBy,
            nameOf: function (f) { return f.name; },
            createdOf: function (f) { return f.createdAt; }
        });
        if (visibleFlows.length === 0) {
            container.appendChild(el('div', {
                className: 'bowire-pane-empty',
                style: 'padding:12px 14px',
                textContent: t('flows.noMatch', { query: flowsSearchQuery })
            }));
            return;
        }
        // Drag-reorder is only meaningful in manual order with no active
        // filter — reordering a name/created-sorted or filtered view
        // wouldn't stick visually.
        var reorderable = !flowsSearchQuery && (flowsSortBy === 'manual' || flowsSortBy === '');
        for (var i = 0; i < visibleFlows.length; i++) {
            container.appendChild(renderFlowListRow(visibleFlows[i].id, reorderable));
        }

        // Bottom "+ New Flow" button retired — primary lives in the
        // sidebar toolbar at the top of this list (see above).
    }


    // One flow row via the shared renderSidebarListItem so Flows carry
    // the same hover-tools + right-click parity + reserved active-slot
    // the Workspaces sidebar defines (#276 house pattern).
    //
    // Handlers resolve the flow by id at click time (never a closure
    // capture) because morphdom preserves row DOM across re-renders —
    // a captured `flow` object could be stale after a rename / delete.
    function renderFlowListRow(flowId, reorderable) {
        var flow = flowsList.find(function (f) { return f.id === flowId; });
        if (!flow) return el('span');
        var isActive = flowEditorSelectedId === flowId;
        var isRunning = flowRunStatus === 'running' && flowRunFlowId === flowId;

        var openFlow = function () { flowEditorSelectedId = flowId; render(); };
        var renameFlow = function () {
            var current = flowsList.find(function (f) { return f.id === flowId; });
            if (!current) return;
            bowirePrompt(t('flows.rename'), { defaultValue: current.name }).then(function (name) {
                var f = flowsList.find(function (x) { return x.id === flowId; });
                if (!f || !name) return;
                f.name = name;
                persistFlows();
                render();
            });
        };
        var dupFlow = function () {
            var copy = duplicateFlow(flowId);
            if (copy) { flowEditorSelectedId = copy.id; toast(t('flows.duplicated'), 'success'); render(); }
        };
        var removeFlow = function () {
            var f = flowsList.find(function (x) { return x.id === flowId; });
            if (!f) return;
            bowireConfirm(t('flows.deleteConfirm', { name: f.name }), function () {
                deleteFlow(flowId);
                toast(t('flows.deleted'), 'success');
                render();
            }, { title: t('flows.delete'), confirmText: t('common.delete'), danger: true });
        };

        var row = renderSidebarListItem({
            id: 'bowire-flow-item-' + flowId,
            icon: 'play',
            name: flow.name,
            meta: String(countNodes(flow.nodes)),
            selected: isActive,
            isActive: isRunning,
            reserveActiveSlot: true,
            activeIcon: 'play',
            activeTitle: t('common.runningTitle'),
            onClick: openFlow,
            tools: [
                { icon: 'copy', title: t('flows.duplicate'), onClick: dupFlow },
                { icon: 'trash', title: t('flows.delete'), danger: true, onClick: removeFlow }
            ],
            onContextMenu: function (e) {
                e.preventDefault();
                showContextMenu(e.clientX, e.clientY, [
                    { label: t('sidebar.open'), onClick: openFlow },
                    { label: t('sidebar.rename'), onClick: renameFlow },
                    { label: t('sidebar.ws.duplicate'), onClick: dupFlow },
                    { label: t('common.delete'), danger: true, onClick: removeFlow }
                ]);
            }
        });

        // #362 — manual drag-reorder via the shared helper.
        if (reorderable) {
            attachListReorder(row, flowId, function (dragId, targetId, after) {
                if (moveInArrayById(flowsList, dragId, targetId, after)) {
                    persistFlows();
                    render();
                }
            });
        }
        return row;
    }

    // ---- Flow Canvas (Main Pane) ----
    function renderFlowCanvas() {
        // Pattern B: workspace-prereq branch first. Flows are
        // workspace-scoped (the sidebar list is filtered by the active
        // workspace) so a no-workspace render would otherwise paint
        // stale-looking emptiness. Operator clicked the rail on
        // purpose — the pane explains the prereq instead of bouncing.
        if (typeof activeWorkspaceId !== 'undefined'
                && !activeWorkspaceId
                && typeof renderWorkspacePrereqEmpty === 'function') {
            var prereqWrap = el('div', { id: 'bowire-flow-canvas-prereq', className: 'bowire-flow-canvas' });
            prereqWrap.appendChild(renderWorkspacePrereqEmpty({
                icon: 'flow',
                railLabel: t('rail.flows'),
                railBody: t('flows.railBody')
            }));
            return prereqWrap;
        }

        var flow = flowsList.find(function (f) { return f.id === flowEditorSelectedId; });

        if (!flow) {
            var emptyWrap = el('div', { id: 'bowire-flow-canvas-empty', className: 'bowire-flow-canvas' });
            var hasFlows = flowsList.length > 0;
            emptyWrap.appendChild(renderEmptyCard({
                icon: 'flow',
                headline: hasFlows ? t('flows.pickOne') : t('flows.noneYet'),
                body: hasFlows
                    ? t('flows.pickHint')
                    : t('flows.emptyHint'),
                actions: hasFlows ? [] : [
                    {
                        label: t('flows.new'),
                        primary: true,
                        onClick: function () {
                            var f = createFlow();
                            flowEditorSelectedId = f.id;
                            render();
                        }
                    },
                    {
                        label: t('flows.browseRecordings'),
                        onClick: function () {
                            railMode = 'recordings';
                            try { localStorage.setItem('bowire_rail_mode', 'recordings'); } catch { /* ignore */ }
                            render();
                        }
                    },
                    // Per-rail welcome tour: walks New flow → add
                    // nodes → reference {{stepN.response}} → Run.
                    // Force-mode so the empty-card CTA re-triggers it
                    // even after the saved-once flag is set.
                    {
                        id: 'bowire-flows-empty-tour-btn',
                        label: t('common.takeTour'),
                        onClick: function () {
                            if (typeof window !== 'undefined'
                                && typeof window.bowireStartBuildFlowTour === 'function') {
                                window.bowireStartBuildFlowTour({ force: true });
                            }
                        }
                    }
                ]
            }));
            return emptyWrap;
        }

        var canvas = el('div', { id: 'bowire-flow-canvas-' + flow.id, className: 'bowire-flow-canvas' });

        // ---- Header ----
        var header = el('div', { className: 'bowire-flow-canvas-header' });
        header.appendChild(el('input', {
            id: 'bowire-flow-name-input',
            type: 'text',
            className: 'bowire-flow-canvas-name',
            value: flow.name,
            spellcheck: 'false',
            onChange: function (e) { flow.name = e.target.value; persistFlows(); render(); }
        }));

        var isRunning = flowRunStatus === 'running' && flowRunFlowId === flow.id;

        // Run
        header.appendChild(el('button', {
            id: 'bowire-flow-run-btn',
            className: 'bowire-flow-canvas-run-btn' + (isRunning ? ' running' : ''),
            disabled: isRunning || countNodes(flow.nodes) === 0,
            title: t('flows.runFlow'),
            onClick: function () { runFlow(flow.id); }
        },
            el('span', { innerHTML: svgIcon('play') }),
            el('span', { textContent: isRunning ? t('flows.running') : t('flows.run') })
        ));

        // Export
        header.appendChild(el('button', {
            id: 'bowire-flow-export-btn',
            className: 'bowire-flow-canvas-action-btn',
            title: t('flows.exportBwf'),
            'aria-label': t('flows.exportBwf'),
            onClick: function () { exportFlow(flow.id); }
        }, el('span', { innerHTML: svgIcon('download') })));

        // #30 -- Export as collection (Postman-style test suite).
        // Flattens the flow's request nodes into a Collection so it
        // can run via the Collection Runner or ship as a CI smoke
        // suite. Non-request nodes (condition / loop / delay /
        // variable) are skipped -- the title spells that out.
        header.appendChild(el('button', {
            id: 'bowire-flow-export-collection-btn',
            className: 'bowire-flow-canvas-action-btn',
            title: t('flows.exportCollectionTitle'),
            'aria-label': t('flows.exportCollection'),
            onClick: function () {
                var colId = convertFlowToCollection(flow.id);
                if (!colId) {
                    toast(t('flows.noRequestNodes'), 'error');
                    return;
                }
                toast(t('flows.collectionCreated'), 'success');
                // Switch to the Collections sidebar view if available
                // so the user lands on the new collection immediately.
                if (typeof setSidebarView === 'function') setSidebarView('collections');
                collectionManagerSelectedId = colId;
                render();
            }
        }, el('span', { textContent: t('flows.toCollectionShort') })));

        // Duplicate flow
        header.appendChild(el('button', {
            id: 'bowire-flow-dup-btn',
            className: 'bowire-flow-canvas-action-btn',
            title: t('flows.duplicate'),
            'aria-label': t('flows.duplicate'),
            onClick: function () {
                var dup = duplicateFlow(flow.id);
                if (dup) { flowEditorSelectedId = dup.id; render(); }
            }
        }, el('span', { innerHTML: svgIcon('copy') })));

        // Import
        header.appendChild(el('button', {
            id: 'bowire-flow-import-btn',
            className: 'bowire-flow-canvas-action-btn',
            title: t('flows.importBwf'),
            'aria-label': t('flows.importBwf'),
            onClick: importFlow
        }, el('span', { innerHTML: svgIcon('upload') })));

        // Delete
        header.appendChild(el('button', {
            id: 'bowire-flow-delete-btn',
            className: 'bowire-flow-canvas-delete-btn',
            title: t('flows.delete'),
            'aria-label': t('flows.delete'),
            onClick: function () {
                bowireConfirm(t('flows.deleteConfirm', { name: flow.name }), function () {
                    var backup = JSON.parse(JSON.stringify(flow));
                    deleteFlow(flow.id);
                    render();
                    toast(t('flows.deletedNamed', { name: backup.name || t('flows.unnamed') }), 'info', {
                        undo: function () { flowsList.push(backup); persistFlows(); flowEditorSelectedId = backup.id; render(); },
                        logAction: { kind: 'flow-delete',
                            titleKey: 'actionLog.flowDeleted',
                            titleParams: { name: backup.name || t('env.unnamed') },
                            undoSpec: { flow: backup } }
                    });
                }, { title: t('flows.delete'), danger: true, confirmText: t('common.delete') });
            }
        }, el('span', { innerHTML: svgIcon('trash') })));

        canvas.appendChild(header);

        // ---- Node Pipeline ----
        var pipeline = el('div', { className: 'bowire-flow-pipeline' });

        pipeline.appendChild(el('div', { className: 'bowire-flow-card bowire-flow-card-start' },
            el('span', { className: 'bowire-flow-card-badge start', textContent: 'START' })
        ));

        renderNodeList(pipeline, flow.nodes, flow, 0);

        // Final add-zone
        pipeline.appendChild(el('div', { className: 'bowire-flow-connector-line' }, createSvgConnector()));
        pipeline.appendChild(createAddZone(flow, flow.nodes));

        pipeline.appendChild(el('div', { className: 'bowire-flow-connector-line' }, createSvgConnector()));
        pipeline.appendChild(el('div', { className: 'bowire-flow-card bowire-flow-card-end' },
            el('span', { className: 'bowire-flow-card-badge end', textContent: 'END' })
        ));

        canvas.appendChild(pipeline);

        // Variable-Watch panel pinned to the canvas footer. Shows the
        // live flowVars bindings (Variable + Foreach + extracted-from-
        // response) so the user can see what ${name} resolves to during
        // / after a run. Empty bindings show a hint instead.
        canvas.appendChild(renderFlowWatchPanel());

        return canvas;
    }

    /**
     * Watch-panel — one row per live flow-var binding. Updated by render()
     * after each runSingleNode tick, so iterations of a Foreach loop
     * visibly cycle the bound ${item}.
     */
    function renderFlowWatchPanel() {
        var panel = el('div', { id: 'bowire-flow-watch', className: 'bowire-flow-watch' });
        panel.appendChild(el('div', { className: 'bowire-flow-watch-header' },
            el('span', { className: 'bowire-flow-watch-title', textContent: t('rb.tab.vars') }),
            el('span', { className: 'bowire-flow-watch-state',
                textContent: flowRunStatus === 'running'
                    ? t('flows.runningLower')
                    : flowRunStatus === 'done'
                        ? t('flows.lastRunComplete')
                        : 'idle' })
        ));

        var entries = Object.keys(flowVars).sort();
        if (entries.length === 0) {
            panel.appendChild(el('div', { className: 'bowire-flow-watch-empty',
                textContent: flowRunStatus === null
                    ? t('flows.noVarsYet')
                    : t('flows.noVarsFromRun')
            }));
            return panel;
        }

        var list = el('div', { className: 'bowire-flow-watch-list' });
        for (var i = 0; i < entries.length; i++) {
            var name = entries[i];
            list.appendChild(el('div', { className: 'bowire-flow-watch-row' },
                el('span', { className: 'bowire-flow-watch-name', textContent: '${' + name + '}' }),
                el('span', { className: 'bowire-flow-watch-value', textContent: truncateForDisplay(flowVars[name]),
                    title: String(flowVars[name]) })
            ));
        }
        panel.appendChild(list);
        return panel;
    }

    /**
     * Suggestion-set for the ${var}-autocomplete dropdown. Combines:
     *   - per-run flow-vars (current run snapshot)
     *   - environment vars (merged global + active env)
     *   - system vars (now, uuid, …)
     *   - response.foo paths (top-level keys from lastResponseJson)
     * Returned as { name, hint } so the dropdown can show a contextual
     * second column without re-fetching each one.
     */
    function flowVariableSuggestions() {
        var seen = new Set();
        var out = [];
        function add(name, hint) {
            if (seen.has(name)) return;
            seen.add(name);
            out.push({ name: name, hint: hint });
        }
        Object.keys(flowVars || {}).forEach(function (k) { add(k, 'flow-var · ' + truncateForDisplay(flowVars[k])); });
        try {
            var merged = (typeof getMergedVars === 'function') ? getMergedVars() : {};
            Object.keys(merged).forEach(function (k) { add(k, 'env · ' + truncateForDisplay(merged[k])); });
        } catch { /* env machinery not ready */ }
        // System vars from history-env.js — hard-coded names since the
        // resolver doesn't expose an enumeration.
        ['now', 'nowMs', 'timestamp', 'uuid', 'random'].forEach(function (k) { add(k, t('flows.varSystem')); });
        // Response chaining
        add('response', t('flows.varLastResponse'));  // i18n-exempt: the variable name the resolver reads
        if (lastResponseJson && typeof lastResponseJson === 'object') {
            var keys = Array.isArray(lastResponseJson)
                ? lastResponseJson.slice(0, 5).map(function (_, i) { return String(i); })
                : Object.keys(lastResponseJson).slice(0, 8);
            keys.forEach(function (k) { add('response.' + k, t('flows.varLastResponseField')); });  // i18n-exempt: the variable path the resolver reads
        }
        return out;
    }

    var NODE_COLORS = {
        request: 'blue',
        condition: 'orange',
        delay: 'gray',
        variable: 'purple',
        loop: 'teal',
        replay: 'rose'
    };

    function renderNodeList(container, nodes, flow, depth) {
        for (var ni = 0; ni < nodes.length; ni++) {
            (function (node, idx, arr) {
                var runResult = flowRunResults[node.id] || null;
                var isActive = flowRunActiveNodeId === node.id;
                var colorClass = NODE_COLORS[node.type] || 'gray';
                var isExpanded = flowExpandedNodeId === node.id;
                var isResultOpen = flowResultExpandedNodeId === node.id;

                // Connector
                container.appendChild(el('div', { className: 'bowire-flow-connector-line' }, createSvgConnector()));

                // Node card
                var card = el('div', {
                    id: 'bowire-flow-node-' + node.id,
                    className: 'bowire-flow-card bowire-flow-card-' + colorClass
                        + (isActive ? ' executing' : '')
                        + (isExpanded ? ' expanded' : '')
                        + (runResult ? (runResult.pass ? ' pass' : ' fail') : '')
                        + (depth > 0 ? ' nested' : ''),
                    draggable: depth === 0 ? 'true' : 'false',
                    onClick: function (e) {
                        if (e.target.closest('.bowire-flow-card-actions') ||
                            e.target.closest('.bowire-flow-card-editor') ||
                            e.target.closest('.bowire-flow-result-viewer')) return;
                        flowExpandedNodeId = isExpanded ? null : node.id;
                        render();
                    }
                });

                // Drag events (top-level only)
                if (depth === 0) {
                    card.addEventListener('dragstart', function (e) {
                        flowDragState = { flowId: flow.id, nodeId: node.id, fromIndex: idx };
                        e.dataTransfer.effectAllowed = 'move';
                        e.dataTransfer.setData('text/plain', node.id);
                        card.classList.add('dragging');
                    });
                    card.addEventListener('dragend', function () {
                        flowDragState = null;
                        card.classList.remove('dragging');
                        var indicators = document.querySelectorAll('.bowire-flow-drop-above,.bowire-flow-drop-below');
                        for (var di = 0; di < indicators.length; di++) indicators[di].classList.remove('bowire-flow-drop-above', 'bowire-flow-drop-below');
                    });
                    card.addEventListener('dragover', function (e) {
                        if (!flowDragState || flowDragState.flowId !== flow.id) return;
                        e.preventDefault();
                        e.dataTransfer.dropEffect = 'move';
                        var rect = card.getBoundingClientRect();
                        var midY = rect.top + rect.height / 2;
                        card.classList.toggle('bowire-flow-drop-above', e.clientY < midY);
                        card.classList.toggle('bowire-flow-drop-below', e.clientY >= midY);
                    });
                    card.addEventListener('dragleave', function () {
                        card.classList.remove('bowire-flow-drop-above', 'bowire-flow-drop-below');
                    });
                    card.addEventListener('drop', function (e) {
                        e.preventDefault();
                        card.classList.remove('bowire-flow-drop-above', 'bowire-flow-drop-below');
                        if (!flowDragState || flowDragState.flowId !== flow.id) return;
                        var rect = card.getBoundingClientRect();
                        var toIdx = e.clientY < rect.top + rect.height / 2 ? idx : idx + 1;
                        if (flowDragState.fromIndex < toIdx) toIdx--;
                        if (flowDragState.fromIndex !== toIdx) {
                            moveNodeInFlow(flow.id, flowDragState.fromIndex, toIdx);
                        }
                        flowDragState = null;
                        render();
                    });
                }

                // Drag handle
                if (depth === 0) {
                    card.appendChild(el('div', {
                        className: 'bowire-flow-card-drag',
                        title: t('rb.kv.dragTitle'),
                        innerHTML: svgIcon('grip')
                    }));
                }

                // Badge
                var badgeText = node.type === 'request' ? 'REQ'
                    : node.type === 'condition' ? 'IF'
                    : node.type === 'delay' ? 'WAIT'
                    : node.type === 'variable' ? 'VAR'
                    : node.type === 'replay' ? 'PLAY'
                    : node.type === 'loop' ? 'LOOP' : '?';
                card.appendChild(el('div', { className: 'bowire-flow-card-badge ' + colorClass, textContent: badgeText }));

                // Content summary
                var content = el('div', { className: 'bowire-flow-card-content' });
                if (node.type === 'request') {
                    content.appendChild(el('div', { className: 'bowire-flow-card-title', textContent: (node.method || 'Untitled') }));
                    var subtitle = (node.service || '') + (node.protocol ? ' \u00B7 ' + node.protocol : '');
                    if (Array.isArray(node.assertions) && node.assertions.length > 0) {
                        subtitle += ' \u00B7 ' + node.assertions.length + ' assert' + (node.assertions.length === 1 ? '' : 's');
                    }
                    content.appendChild(el('div', { className: 'bowire-flow-card-subtitle', textContent: subtitle }));
                } else if (node.type === 'delay') {
                    content.appendChild(el('div', { className: 'bowire-flow-card-title',
    textContent: t('flows.nodeDelay', { ms: node.delayMs || 1000 }) }));
                } else if (node.type === 'condition') {
                    content.appendChild(el('div', { className: 'bowire-flow-card-title', textContent: t('flows.nodeCondition') }));
                    content.appendChild(el('div', { className: 'bowire-flow-card-subtitle',
                        textContent: (node.conditionPath || '') + ' ' + opLabel(node.conditionOp) + ' ' + (node.conditionValue || '') }));
                } else if (node.type === 'variable') {
                    content.appendChild(el('div', { className: 'bowire-flow-card-title', textContent: t('flows.nodeVariable') }));
                    content.appendChild(el('div', { className: 'bowire-flow-card-subtitle',
                        // i18n-exempt: the variable expression the node writes,
                        // shown as it will appear in the request.
                        textContent: (node.varName || '') + ' = {{prev.'
                            + (node.path || '') + '}}' }));
                } else if (node.type === 'replay') {
                    var replaySpec = node.replay || {};
                    content.appendChild(el('div', { className: 'bowire-flow-card-title', textContent: t('flows.nodeReplay') }));
                    content.appendChild(el('div', { className: 'bowire-flow-card-subtitle',
                        textContent: (replaySpec.recording ? replaySpec.recording.name : t('flows.replayNoRecording'))
                            + ' \u00B7 ' + (replaySpec.pace === 'fast' ? t('flows.replayPaceFast') : t('flows.replayPaceOriginal')) }));
                } else if (node.type === 'loop') {
                    var loopTypeForLabel = node.loopType || 'count';
                    var loopLabel = loopTypeForLabel === 'while'
                        ? t('flows.whileSummary', {
    path: node.conditionPath || '',
    op: opLabel(node.conditionOp),
    value: node.conditionValue || ''
})
                        : loopTypeForLabel === 'foreach'
                            ? t('flows.foreachSummary', {
    source: node.loopSource || '?',
    variable: '{{' + (node.loopItemVar || 'item') + '}}'
})
                            : t('flows.repeatSummary', { count: node.loopCount || 1 });
                    content.appendChild(el('div', { className: 'bowire-flow-card-title', textContent: t('flows.nodeLoop') }));
                    content.appendChild(el('div', { className: 'bowire-flow-card-subtitle', textContent: loopLabel }));
                }
                card.appendChild(content);

                // Run result indicator + response viewer toggle
                if (runResult) {
                    card.appendChild(el('span', {
                        className: 'bowire-flow-card-status ' + (runResult.pass ? 'pass' : 'fail'),
                        textContent: runResult.pass ? '\u2713' : '\u2717'
                    }));
                    if (runResult.durationMs) {
                        card.appendChild(el('span', { className: 'bowire-flow-card-timing', textContent: runResult.durationMs + 'ms' }));
                    }
                    // Response viewer toggle button
                    if (runResult.response || runResult.error) {
                        card.appendChild(el('button', {
                            className: 'bowire-flow-card-action-btn' + (isResultOpen ? ' active' : ''),
                            title: isResultOpen ? t('flows.hideResponse') : t('flows.showResponse'),
                            'aria-label': isResultOpen ? t('flows.hideResponse') : t('flows.showResponse'),
                            innerHTML: svgIcon('info'),
                            onClick: function (e) {
                                e.stopPropagation();
                                flowResultExpandedNodeId = isResultOpen ? null : node.id;
                                render();
                            }
                        }));
                    }
                }

                // Actions toolbar
                var actions = el('div', { className: 'bowire-flow-card-actions' });
                if (depth === 0 && idx > 0) {
                    actions.appendChild(el('button', {
                        className: 'bowire-flow-card-action-btn', title: t('common.moveUp'),
                        'aria-label': t('common.moveUp'),
                        innerHTML: svgIcon('chevronUp'),
                        onClick: function (e) { e.stopPropagation(); moveNodeInArray(arr, idx, idx - 1); persistFlows(); render(); }
                    }));
                }
                if (depth === 0 && idx < arr.length - 1) {
                    actions.appendChild(el('button', {
                        className: 'bowire-flow-card-action-btn', title: t('common.moveDown'),
                        'aria-label': t('common.moveDown'),
                        innerHTML: svgIcon('chevronDown'),
                        onClick: function (e) { e.stopPropagation(); moveNodeInArray(arr, idx, idx + 1); persistFlows(); render(); }
                    }));
                }
                actions.appendChild(el('button', {
                    className: 'bowire-flow-card-action-btn', title: t('sidebar.ws.duplicate'),
                    'aria-label': t('sidebar.ws.duplicate'),
                    innerHTML: svgIcon('copy'),
                    onClick: function (e) { e.stopPropagation(); duplicateNode(flow.id, node.id); render(); }
                }));
                actions.appendChild(el('button', {
                    className: 'bowire-flow-card-action-btn danger', title: t('sidebar.removeConfirm'),
                    'aria-label': t('sidebar.removeConfirm'),
                    innerHTML: svgIcon('trash'),
                    onClick: function (e) { e.stopPropagation(); removeNodeFromFlow(flow.id, node.id); render(); }
                }));
                card.appendChild(actions);

                // ---- Expanded Inline Editor ----
                if (isExpanded) {
                    var editor = el('div', { className: 'bowire-flow-card-editor' });
                    if (node.type === 'request') {
                        editor.appendChild(flowField(t('flows.fieldProtocol'), 'select', node.protocol || '', function (v) {
                            // Changing the protocol invalidates any previously-picked
                            // service / method: services are scoped to a protocol via
                            // s.source, so the old name almost certainly doesn't exist
                            // on the new protocol. Drop the auto-filled Server URL too
                            // so the next service-pick can re-seed it without the
                            // operator having to clear stale text by hand (#298).
                            node.protocol = v;
                            node.service = '';
                            node.method = '';
                            node.methodType = '';
                            node.serverUrl = '';
                            // Default back to schema-driven picking on protocol change;
                            // the old 'custom' toggle was a per-protocol preference.
                            if (node.serviceMethodMode === 'custom') node.serviceMethodMode = 'discovered';
                            persistFlows();
                            render();
                        }, protocols.map(function (p) { return { value: p.id, label: p.name }; })));
                        // Schema-aware picker: when the workbench has
                        // already discovered services, present
                        // Service + Method as dropdowns scoped to the
                        // chosen protocol. Operators can drop back to
                        // free-text via the "Custom" toggle for ad-hoc
                        // services that aren't part of the discovery
                        // tree yet (recordings from a different server,
                        // schema-less HTTP endpoints, ...).
                        editor.appendChild(renderServiceMethodPicker(node));
                        editor.appendChild(flowField(t('flows.fieldServerUrl'), 'text', node.serverUrl || '', function (v) { node.serverUrl = v; persistFlows(); }));
                        editor.appendChild(flowField(t('flows.fieldBody'), 'textarea', node.body || '{}', function (v) { node.body = v; persistFlows(); }));
                        // #1058 - the step's own pre-request and post-response
                        // scripts, the Scripts tab's ctx surface.
                        editor.appendChild(renderStepScriptEditor(node, 'pre'));
                        editor.appendChild(renderStepScriptEditor(node, 'post'));
                        // Inline assertions: turn the request-node into
                        // a fully-validated probe without an extra chain
                        // of downstream Condition-nodes.
                        editor.appendChild(renderAssertionsEditor(node));
                        // #171 / #174 — snapshot baseline + data-driven
                        // rows. Authored here, consumed by `bowire test`;
                        // the in-browser runner ignores both for now.
                        editor.appendChild(renderSnapshotEditor(node));
                        // #1071 - run the MCP App the tool shows and expect a message from it.
                        if ((node.protocol || '') === 'mcp') editor.appendChild(renderAppExpectationEditor(node));
                        // #1050 - frames expected on a stream after the call.
                        editor.appendChild(renderStreamExpectationEditor(node));
                        editor.appendChild(renderDataEditor(node));
                    } else if (node.type === 'delay') {
                        editor.appendChild(flowField(t('flows.fieldDelay'), 'number', String(node.delayMs || 1000), function (v) { node.delayMs = parseInt(v, 10) || 1000; persistFlows(); }));
                    } else if (node.type === 'condition') {
                        editor.appendChild(flowField(t('flows.fieldPath'), 'text', node.conditionPath || '', function (v) { node.conditionPath = v; persistFlows(); }));
                        editor.appendChild(flowField(t('flows.fieldOperator'), 'select', node.conditionOp || 'eq', function (v) { node.conditionOp = v; persistFlows(); },
                            [{ value: 'eq', label: '==' }, { value: 'neq', label: '!=' }, { value: 'gt', label: '>' }, { value: 'lt', label: '<' },
                             { value: 'contains', label: 'contains' }, { value: 'exists', label: 'exists' }]));
                        editor.appendChild(flowField(t('rb.kv.value'), 'text', node.conditionValue || '', function (v) { node.conditionValue = v; persistFlows(); }));
                    } else if (node.type === 'variable') {
                        editor.appendChild(flowField(t('flows.fieldVarName'), 'text', node.varName || '', function (v) { node.varName = v; persistFlows(); }));
                        editor.appendChild(flowField(t('flows.fieldResponsePath'), 'text', node.path || '', function (v) { node.path = v; persistFlows(); }));
                    } else if (node.type === 'replay') {
                        editor.appendChild(renderReplayEditor(node));
                    } else if (node.type === 'loop') {
                        var loopTypeNow = node.loopType || 'count';
                        editor.appendChild(flowField(t('flows.fieldLoopType'), 'select', loopTypeNow, function (v) { node.loopType = v; persistFlows(); render(); },
                            [
                                { value: 'count', label: t('flows.loopCount') },
                                { value: 'while', label: t('flows.loopWhile') },
                                { value: 'foreach', label: t('flows.loopForeach') },
                            ]));
                        if (loopTypeNow === 'count') {
                            editor.appendChild(flowField(t('flows.fieldIterations'), 'number', String(node.loopCount || 1), function (v) { node.loopCount = parseInt(v, 10) || 1; persistFlows(); }));
                        } else if (loopTypeNow === 'foreach') {
                            editor.appendChild(flowField(t('flows.fieldLoopSource'), 'text', node.loopSource || '', function (v) { node.loopSource = v; persistFlows(); }));
                            editor.appendChild(flowField(t('flows.fieldItemVar'), 'text', node.loopItemVar || 'item', function (v) { node.loopItemVar = v; persistFlows(); }));
                        } else {
                            editor.appendChild(flowField(t('flows.fieldPath'), 'text', node.conditionPath || '', function (v) { node.conditionPath = v; persistFlows(); }));
                            editor.appendChild(flowField(t('flows.fieldOperator'), 'select', node.conditionOp || 'eq', function (v) { node.conditionOp = v; persistFlows(); },
                                [{ value: 'eq', label: '==' }, { value: 'neq', label: '!=' }, { value: 'gt', label: '>' }, { value: 'lt', label: '<' },
                                 { value: 'contains', label: 'contains' }, { value: 'exists', label: 'exists' }]));
                            editor.appendChild(flowField(t('rb.kv.value'), 'text', node.conditionValue || '', function (v) { node.conditionValue = v; persistFlows(); }));
                        }
                    }
                    card.appendChild(editor);
                }

                // ---- Response Viewer ----
                if (isResultOpen && runResult) {
                    var viewer = el('div', { className: 'bowire-flow-result-viewer' });
                    viewer.appendChild(el('div', { className: 'bowire-flow-result-header' },
                        el('span', { className: 'bowire-flow-result-status ' + (runResult.pass ? 'pass' : 'fail'),
                            textContent: runResult.status }),
                        runResult.durationMs ? el('span', { className: 'bowire-flow-result-time', textContent: runResult.durationMs + 'ms' }) : null
                    ));
                    // #174 — per-row outcomes for a data-driven step. The
                    // header already carries "n/m rows"; these say which
                    // ones, because "3/4" without the failing label is a
                    // reason to re-run rather than an answer.
                    if (Array.isArray(runResult.rows) && runResult.rows.length > 0) {
                        var rowList = el('div', { className: 'bowire-flow-assertion-results' });
                        for (var rri = 0; rri < runResult.rows.length; rri++) {
                            var r = runResult.rows[rri];
                            var rowLine = (r.pass ? '\u2713 ' : '\u2717 ')
                                + t('flows.dataRowOne', { label: r.label })
                                + ' \u00b7 ' + r.status;
                            rowList.appendChild(el('div', {
                                className: 'bowire-flow-assertion-result ' + (r.pass ? 'pass' : 'fail'),
                                textContent: rowLine,
                            }));
                        }
                        viewer.appendChild(rowList);
                    }
                    // #171 — snapshot: what drifted, and the one action that
                    // resolves it. Re-baselining used to mean leaving here
                    // for `bowire test --update-snapshots`, so the person
                    // who could see the drift could not act on it.
                    if (runResult.snapshot) {
                        var snap = runResult.snapshot;
                        var snapBox = el('div', { className: 'bowire-flow-assertion-results' });

                        if (snap.unavailable) {
                            snapBox.appendChild(el('div', {
                                className: 'bowire-flow-assertion-result fail',
                                textContent: t('flows.snapshotUnavailable', { reason: snap.unavailable })
                            }));
                        } else if (!snap.captured) {
                            // Not the same as "no differences": nothing has
                            // been guarding this step at all.
                            snapBox.appendChild(el('div', {
                                className: 'bowire-flow-assertion-result',
                                textContent: t('flows.snapshotNone')
                            }));
                        } else if (snap.justApproved) {
                            snapBox.appendChild(el('div', {
                                className: 'bowire-flow-assertion-result pass',
                                textContent: t('flows.snapshotApproved', { file: snap.file })
                            }));
                        } else if (!snap.diffs || snap.diffs.length === 0) {
                            snapBox.appendChild(el('div', {
                                className: 'bowire-flow-assertion-result pass',
                                textContent: t('flows.snapshotHolds')
                            }));
                        } else {
                            snapBox.appendChild(el('div', {
                                className: 'bowire-flow-assertion-result fail',
                                textContent: t('flows.snapshotDrift', { count: snap.diffs.length })
                            }));
                            for (var sdi = 0; sdi < snap.diffs.length; sdi++) {
                                snapBox.appendChild(el('div', {
                                    className: 'bowire-flow-assertion-result fail',
                                    textContent: snap.diffs[sdi]
                                }));
                            }
                        }

                        // Offered whenever there is something to accept --
                        // drift, or a step with no baseline yet.
                        if (!snap.unavailable && !snap.justApproved
                            && (!snap.captured || (snap.diffs && snap.diffs.length > 0))) {
                            (function (capturedNode) {
                                snapBox.appendChild(el('button', {
                                    className: 'bowire-flow-card-action-btn',
                                    textContent: snap.captured
                                        ? t('flows.snapshotApprove')
                                        : t('flows.snapshotCapture'),
                                    onClick: function (e) {
                                        e.stopPropagation();
                                        approveSnapshot(flow.id, capturedNode);
                                    }
                                }));
                            })(node);
                        }

                        viewer.appendChild(snapBox);
                    }

                    // Assertion outcomes — one row per evaluated tuple.
                    if (Array.isArray(runResult.assertions) && runResult.assertions.length > 0) {
                        var assertList = el('div', { className: 'bowire-flow-assertion-results' });
                        for (var ari = 0; ari < runResult.assertions.length; ari++) {
                            var a = runResult.assertions[ari];
                            var opLbl = opLabel(a.op);
                            var line = a.op === 'exists' || a.op === 'missing'
                                ? a.path + ' ' + opLbl
                                : a.path + ' ' + opLbl + ' ' + a.expected;
                            var detail = a.pass
                                ? '✓ ' + line
                                : '✗ ' + line + ' — got: ' + truncateForDisplay(a.actual);
                            assertList.appendChild(el('div', {
                                className: 'bowire-flow-assertion-result ' + (a.pass ? 'pass' : 'fail'),
                                textContent: detail,
                            }));
                        }
                        viewer.appendChild(assertList);
                    }
                    if (runResult.error) {
                        viewer.appendChild(el('pre', { className: 'bowire-flow-result-body error', textContent: runResult.error }));
                    }
                    if (runResult.response) {
                        var json;
                        try { json = typeof runResult.response === 'string' ? runResult.response : JSON.stringify(runResult.response, null, 2); } catch { json = String(runResult.response); }
                        viewer.appendChild(el('pre', { className: 'bowire-flow-result-body', textContent: json }));
                    }
                    card.appendChild(viewer);
                }

                container.appendChild(card);

                // ---- Render branches for condition nodes ----
                if (node.type === 'condition') {
                    var branchWrapper = el('div', { className: 'bowire-flow-branches' });

                    // True branch
                    var trueBranchEl = el('div', { className: 'bowire-flow-branch bowire-flow-branch-true' });
                    trueBranchEl.appendChild(el('div', { className: 'bowire-flow-branch-label true' },
                        el('span', { textContent: t('flows.branchTrue') })
                    ));
                    if (node.trueBranch && node.trueBranch.length > 0) {
                        renderNodeList(trueBranchEl, node.trueBranch, flow, depth + 1);
                    }
                    trueBranchEl.appendChild(el('div', { className: 'bowire-flow-branch-add' }));
                    trueBranchEl.lastChild.appendChild(createAddZone(flow, node.trueBranch || [], true));
                    branchWrapper.appendChild(trueBranchEl);

                    // False branch
                    var falseBranchEl = el('div', { className: 'bowire-flow-branch bowire-flow-branch-false' });
                    falseBranchEl.appendChild(el('div', { className: 'bowire-flow-branch-label false' },
                        el('span', { textContent: t('flows.branchFalse') })
                    ));
                    if (node.falseBranch && node.falseBranch.length > 0) {
                        renderNodeList(falseBranchEl, node.falseBranch, flow, depth + 1);
                    }
                    falseBranchEl.appendChild(el('div', { className: 'bowire-flow-branch-add' }));
                    falseBranchEl.lastChild.appendChild(createAddZone(flow, node.falseBranch || [], true));
                    branchWrapper.appendChild(falseBranchEl);

                    container.appendChild(branchWrapper);

                    // Merge indicator
                    container.appendChild(el('div', { className: 'bowire-flow-connector-line' }, createSvgConnector()));
                    container.appendChild(el('div', { className: 'bowire-flow-merge-indicator' },
                        el('span', { textContent: t('flows.merge') })
                    ));
                }

                // ---- Render body for loop nodes ----
                if (node.type === 'loop') {
                    var loopBody = el('div', { className: 'bowire-flow-loop-body' });
                    loopBody.appendChild(el('div', { className: 'bowire-flow-branch-label loop' },
                        el('span', { textContent: t('flows.loopBody') })
                    ));
                    if (node.body && node.body.length > 0) {
                        renderNodeList(loopBody, node.body, flow, depth + 1);
                    }
                    loopBody.appendChild(el('div', { className: 'bowire-flow-branch-add' }));
                    loopBody.lastChild.appendChild(createAddZone(flow, node.body || [], true));
                    container.appendChild(loopBody);

                    container.appendChild(el('div', { className: 'bowire-flow-connector-line' }, createSvgConnector()));
                    container.appendChild(el('div', { className: 'bowire-flow-merge-indicator' },
                        el('span', { textContent: t('flows.loopEnd') })
                    ));
                }

            })(nodes[ni], ni, nodes);
        }
    }

    function opLabel(op) {
        var labels = {
            eq: '==', equals: '==',
            neq: '!=', 'not-equals': '!=', ne: '!=',
            gt: '>', gte: '>=',
            lt: '<', lte: '<=',
            contains: '\u2283',
            regex: '~', matches: '~',
            exists: '\u2203',
            missing: '\u2204', 'not-exists': '\u2204',
        };
        return labels[op] || op || '==';
    }

    function createAddZone(flow, targetArray, compact) {
        var zone = el('div', { className: 'bowire-flow-add-zone' + (compact ? ' compact' : '') });
        var types = [
            { type: 'request', label: t('flows.addRequest'), color: 'blue' },
            { type: 'delay', label: t('flows.addDelay'), color: 'gray' },
            { type: 'condition', label: t('flows.addCondition'), color: 'orange' },
            { type: 'variable', label: t('flows.addVariable'), color: 'purple' },
            { type: 'loop', label: t('flows.addLoop'), color: 'teal' },
            { type: 'replay', label: t('flows.addReplay'), color: 'rose' }
        ];
        for (var ti = 0; ti < types.length; ti++) {
            (function (kind) {
                zone.appendChild(el('button', {
                    className: 'bowire-flow-add-btn bowire-flow-add-btn-' + kind.color,
                    onClick: function () {
                        var defaults = {
                            request: { type: 'request', protocol: protocols.length > 0 ? protocols[0].id : 'grpc', service: '', method: '', body: '{}', assertions: [] },
                            delay: { type: 'delay', delayMs: 1000 },
                            condition: { type: 'condition', conditionPath: 'status', conditionOp: 'eq', conditionValue: 'OK', trueBranch: [], falseBranch: [] },
                            variable: { type: 'variable', varName: 'myVar', path: '' },
                            loop: { type: 'loop', loopType: 'count', loopCount: 3, body: [] },
                            replay: { type: 'replay', replay: { pace: 'original' } }
                        };
                        addNodeToFlow(flow.id, defaults[kind.type], targetArray);
                        render();
                    }
                }, el('span', { textContent: kind.label })));
            })(types[ti]);
        }
        return zone;
    }

    // Helper: creates a labeled form field for the inline node editor.
    // #1124 - the chosen option carries the selected attribute as well as the
    // property: morphdom picks a select's option by the attribute, and with
    // the property alone a re-render leaves the field blank.
    function markSelected(opt) {
        opt.selected = true;
        opt.setAttribute('selected', 'selected');
    }

    function flowField(label, type, value, onChange, options) {
        var row = el('div', { className: 'bowire-flow-field' });
        row.appendChild(el('label', { className: 'bowire-flow-field-label', textContent: label }));
        if (type === 'select' && options) {
            var sel = el('select', {
                className: 'bowire-flow-field-input',
                onChange: function (e) { onChange(e.target.value); }
            });
            for (var oi = 0; oi < options.length; oi++) {
                var opt = el('option', { value: options[oi].value, textContent: options[oi].label });
                if (options[oi].value === value) markSelected(opt);
                sel.appendChild(opt);
            }
            row.appendChild(sel);
        } else if (type === 'textarea') {
            var ta = el('textarea', {
                className: 'bowire-flow-field-input bowire-flow-field-textarea',
                value: value,
                spellcheck: 'false',
                rows: '4',
                onInput: function (e) { onChange(e.target.value); }
            });
            attachFlowVarAutocomplete(ta);
            row.appendChild(ta);
        } else {
            var input = el('input', {
                type: type || 'text',
                className: 'bowire-flow-field-input',
                value: value,
                spellcheck: 'false',
                onInput: function (e) { onChange(e.target.value); }
            });
            // Numeric inputs (delay, count) don't need autocomplete.
            if (type !== 'number') attachFlowVarAutocomplete(input);
            row.appendChild(input);
        }
        return row;
    }

    /**
     * Attach a ${var}-autocomplete dropdown to an input / textarea.
     * The dropdown appears as the user types `${`, filtered by what's
     * after the cursor's open-brace, and inserts the chosen variable
     * including the closing brace. Lightweight — no virtualisation,
     * the suggestion set rarely exceeds 10 entries.
     */
    function attachFlowVarAutocomplete(field) {
        var dropdown = null;
        var activeIndex = 0;
        var lastSuggestions = [];

        function close() {
            if (dropdown && dropdown.parentNode) dropdown.parentNode.removeChild(dropdown);
            dropdown = null;
            activeIndex = 0;
        }

        function position() {
            if (!dropdown) return;
            var rect = field.getBoundingClientRect();
            dropdown.style.left = rect.left + 'px';
            dropdown.style.top = (rect.bottom + 2) + 'px';
            dropdown.style.minWidth = rect.width + 'px';
        }

        function detectOpenBracePrefix() {
            var val = field.value;
            var pos = field.selectionStart;
            if (typeof pos !== 'number') return null;
            // Walk back from cursor until we find `${` without a `}`
            // between cursor and the brace pair start.
            for (var i = pos - 1; i >= 0; i--) {
                var ch = val.charAt(i);
                if (ch === '}') return null;
                if (ch === '{' && i > 0 && val.charAt(i - 1) === '$') {
                    return { start: i - 1, query: val.substring(i + 1, pos) };
                }
            }
            return null;
        }

        function render() {
            var ctx = detectOpenBracePrefix();
            if (!ctx) { close(); return; }
            var suggestions = flowVariableSuggestions();
            var q = ctx.query.toLowerCase();
            var filtered = suggestions.filter(function (s) {
                return q === '' || s.name.toLowerCase().indexOf(q) !== -1;
            });
            if (filtered.length === 0) { close(); return; }
            lastSuggestions = filtered;
            if (!dropdown) {
                dropdown = el('div', { className: 'bowire-flow-var-autocomplete' });
                document.body.appendChild(dropdown);
            }
            dropdown.innerHTML = '';
            activeIndex = Math.min(activeIndex, filtered.length - 1);
            for (var i = 0; i < filtered.length; i++) {
                (function (entry, idx) {
                    var row = el('div', {
                        className: 'bowire-flow-var-autocomplete-row' + (idx === activeIndex ? ' active' : ''),
                        onMouseDown: function (e) { e.preventDefault(); choose(idx); },
                    },
                        el('span', { className: 'bowire-flow-var-autocomplete-name', textContent: '${' + entry.name + '}' }),
                        el('span', { className: 'bowire-flow-var-autocomplete-hint', textContent: entry.hint || '' })
                    );
                    dropdown.appendChild(row);
                })(filtered[i], i);
            }
            position();
        }

        function choose(idx) {
            var ctx = detectOpenBracePrefix();
            if (!ctx || !lastSuggestions[idx]) { close(); return; }
            var entry = lastSuggestions[idx];
            var val = field.value;
            var before = val.substring(0, ctx.start);
            var after = val.substring(field.selectionStart);
            // Trim a trailing `}` from `after` so we don't double-close.
            var insertion = '${' + entry.name + '}';
            field.value = before + insertion + after;
            var caret = before.length + insertion.length;
            field.setSelectionRange(caret, caret);
            field.dispatchEvent(new Event('input', { bubbles: true }));
            close();
        }

        field.addEventListener('keydown', function (e) {
            if (!dropdown) return;
            if (e.key === 'ArrowDown') {
                e.preventDefault();
                activeIndex = (activeIndex + 1) % lastSuggestions.length;
                render();
            } else if (e.key === 'ArrowUp') {
                e.preventDefault();
                activeIndex = (activeIndex - 1 + lastSuggestions.length) % lastSuggestions.length;
                render();
            } else if (e.key === 'Enter' || e.key === 'Tab') {
                e.preventDefault();
                choose(activeIndex);
            } else if (e.key === 'Escape') {
                close();
            }
        });
        field.addEventListener('input', render);
        field.addEventListener('blur', function () { setTimeout(close, 100); });
    }

    /**
     * Schema-aware Service / Method picker. When the workbench has
     * discovered services (`services` global state), the request-node
     * binds to a (service, method) pair via dropdowns scoped to the
     * chosen protocol. Falling back to free-text via the "Custom" toggle
     * keeps the editor usable for ad-hoc services that aren't in the
     * discovery tree (different server, schema-less HTTP, …).
     *
     * Selecting a method pre-fills:
     *   • node.method (display name)
     *   • node.service (display name)
     *   • node.body — empty `{}` for now; the schema-form-driven sample
     *     payload is a follow-up since BowireFieldInfo isn't shipped
     *     into the flow runner's HTTP path yet.
     */
    function renderServiceMethodPicker(node) {
        var wrap = el('div', { className: 'bowire-flow-service-picker' });
        var protoId = node.protocol || (protocols.length > 0 ? protocols[0].id : null);
        var protoServices = (services || []).filter(function (s) {
            return !protoId || s.source === protoId;
        });
        var useCustom = node.serviceMethodMode === 'custom' || protoServices.length === 0;

        // Toggle row — only meaningful when discovery DOES have results.
        if (protoServices.length > 0) {
            wrap.appendChild(el('div', { className: 'bowire-flow-service-picker-toggle' },
                el('label', { className: 'bowire-flow-field-label' }, el('span', { textContent: t('flows.fieldService') })),
                el('button', {
                    type: 'button',
                    className: 'bowire-flow-service-picker-mode' + (useCustom ? '' : ' active'),
                    onClick: function (e) {
                        e.stopPropagation();
                        node.serviceMethodMode = 'discovered';
                        persistFlows();
                        render();
                    },
                    textContent: t('flows.fromDiscovery', { count: protoServices.length }),
                }),
                el('button', {
                    type: 'button',
                    className: 'bowire-flow-service-picker-mode' + (useCustom ? ' active' : ''),
                    onClick: function (e) {
                        e.stopPropagation();
                        node.serviceMethodMode = 'custom';
                        persistFlows();
                        render();
                    },
                    textContent: t('parallel.custom'),
                })
            ));
        }

        if (useCustom) {
            wrap.appendChild(flowField(t('flows.fieldService'), 'text', node.service || '', function (v) { node.service = v; persistFlows(); }));
            wrap.appendChild(flowField(t('bench.targetMethod'), 'text', node.method || '', function (v) { node.method = v; persistFlows(); }));
            return wrap;
        }

        // Discovered-mode: dropdowns.
        var serviceOptions = [{ value: '', label: t('flows.pickService') }].concat(
            protoServices.map(function (s) { return { value: s.name, label: s.name }; })
        );
        wrap.appendChild(flowField(t('flows.fieldService'), 'select', node.service || '', function (v) {
            node.service = v;
            // Clear method when service changes — the previous selection
            // probably doesn't exist on the new service.
            node.method = '';
            node.methodType = '';
            // Auto-fill the Server URL from the picked service's discovery
            // origin so the operator doesn't have to re-type a value the
            // workbench already knows. Empty-out when the service is cleared
            // so the field tracks the picker faithfully (#298).
            var picked = protoServices.find(function (s) { return s.name === v; });
            node.serverUrl = (picked && picked.originUrl) ? picked.originUrl : '';
            // Pre-pick the method when the service exposes exactly one —
            // the dropdown would only ever resolve to that one entry, so
            // forcing an extra click adds nothing (#298 acceptance).
            if (picked && Array.isArray(picked.methods) && picked.methods.length === 1) {
                var only = picked.methods[0];
                node.method = only.name;
                node.methodType = only.methodType || 'Unary';
            }
            persistFlows();
            render();
        }, serviceOptions));

        var chosenService = protoServices.find(function (s) { return s.name === node.service; });
        var methodOptions = chosenService && Array.isArray(chosenService.methods)
            ? [{ value: '', label: t('flows.pickMethod') }].concat(
                chosenService.methods.map(function (m) {
                    var label = m.name + (m.methodType && m.methodType !== 'Unary' ? '  · ' + m.methodType : '');
                    return { value: m.name, label: label };
                }))
            : [{ value: '', label: t('flows.pickServiceFirst') }];
        wrap.appendChild(flowField(t('bench.targetMethod'), 'select', node.method || '', function (v) {
            node.method = v;
            // Carry the methodType alongside the name so streaming-aware
            // codepaths (collection conversion at line 584, future runner
            // hooks) don't have to re-resolve it from the discovery tree.
            var picked = chosenService && Array.isArray(chosenService.methods)
                ? chosenService.methods.find(function (m) { return m.name === v; })
                : null;
            node.methodType = picked && picked.methodType ? picked.methodType : 'Unary';
            persistFlows();
            render();
        }, methodOptions));

        return wrap;
    }

    /**
     * Inline-assertion editor — rendered inside the expanded
     * Request-Node editor. Each row carries Kind / Target / Operator /
     * Expected so the operator can build "status equals 200",
     * "$.user.id equals 42", "header[content-type] contains json",
     * or "latency <= 500" without learning the underlying path syntax.
     *
     * Persisted shape mixes v2.2 (kind+target) with v2.1 ({path}). The
     * runner's resolveExpectation handles both, so existing saved flows
     * keep validating after the upgrade. The Add-row button appends a
     * fresh entry seeded with the most-common shape (status equals OK);
     * per-row × removes. Kind selection re-seeds Target / Operator so
     * a kind switch lands on a coherent default instead of a half-set
     * row.
     */
    function renderAssertionsEditor(node) {
        if (!Array.isArray(node.assertions)) node.assertions = [];
        // Lazy upgrade — surface a `kind` on rows that pre-date v2.2 so
        // the editor's kind-dropdown reflects what the row actually
        // targets. Persisted on the next persistFlows() call.
        for (var li = 0; li < node.assertions.length; li++) {
            var lr = node.assertions[li];
            if (lr && !lr.kind) {
                if (lr.path === 'status') lr.kind = 'status';
                else if (lr.path === 'durationMs') lr.kind = 'latency';
                else if (lr.path === 'response' || !lr.path) lr.kind = 'body-text';
                else if (typeof lr.path === 'string' && lr.path.toLowerCase().indexOf('header:') === 0) {
                    lr.kind = 'header';
                    lr.target = lr.path.substring('header:'.length);
                } else {
                    lr.kind = 'body-path';
                    lr.target = lr.path;
                }
            }
        }

        var wrap = el('div', { className: 'bowire-flow-assertions' });

        var header = el('div', { className: 'bowire-flow-assertions-header' },
            el('span', { className: 'bowire-flow-assertions-title', textContent: t('flows.expect') }),
            el('button', {
                className: 'bowire-flow-card-action-btn',
                title: t('flows.addExpectation'),
                'aria-label': t('flows.addExpectation'),
                innerHTML: svgIcon('plus'),
                onClick: function (e) {
                    e.stopPropagation();
                    node.assertions.push({ kind: 'status', op: 'eq', value: 'OK' });
                    persistFlows();
                    render();
                },
            })
        );
        wrap.appendChild(header);

        if (node.assertions.length === 0) {
            wrap.appendChild(el('div', { className: 'bowire-flow-assertions-empty',
                textContent: t('flows.noExpectations') }));
            return wrap;
        }

        for (var ai = 0; ai < node.assertions.length; ai++) {
            wrap.appendChild(renderAssertionRow(node, node.assertions[ai], ai));
        }
        return wrap;
    }

    function renderAssertionRow(node, assertion, idx) {
        var row = el('div', { className: 'bowire-flow-assertion-row' });

        var kindSel = el('select', {
            className: 'bowire-flow-field-input bowire-flow-assertion-kind',
            title: t('flows.whatToCheck'),
            onChange: function (e) {
                var newKind = e.target.value;
                node.assertions[idx].kind = newKind;
                // Reseed target + op so the row stays coherent. Without
                // this the user lands on (kind=latency, target=$.id,
                // op=contains) which can't pass on any envelope.
                if (newKind === 'status') {
                    node.assertions[idx].target = null;
                    node.assertions[idx].path = 'status';
                    if (!isStringOp(node.assertions[idx].op)) node.assertions[idx].op = 'eq';
                } else if (newKind === 'latency') {
                    node.assertions[idx].target = null;
                    node.assertions[idx].path = 'durationMs';
                    if (!isNumericOp(node.assertions[idx].op)) node.assertions[idx].op = 'lt';
                    if (!node.assertions[idx].value) node.assertions[idx].value = '500';
                } else if (newKind === 'header') {
                    if (!node.assertions[idx].target) node.assertions[idx].target = 'content-type';
                    node.assertions[idx].path = 'header:' + node.assertions[idx].target;
                    if (!isStringOp(node.assertions[idx].op)) node.assertions[idx].op = 'contains';
                } else if (newKind === 'body-text') {
                    node.assertions[idx].target = null;
                    node.assertions[idx].path = 'response';
                    if (!isStringOp(node.assertions[idx].op)) node.assertions[idx].op = 'contains';
                } else { // body-path
                    if (!node.assertions[idx].target) node.assertions[idx].target = '$.id';
                    node.assertions[idx].path = node.assertions[idx].target;
                    if (!node.assertions[idx].op) node.assertions[idx].op = 'eq';
                }
                persistFlows();
                render();
            },
        });
        var kindEntries = [
            { value: 'status',    label: t('flows.expectStatus') },
            { value: 'header',    label: t('rb.tab.header') },
            { value: 'body-path', label: t('flows.expectBodyPath') },
            { value: 'body-text', label: t('flows.expectBodyText') },
            { value: 'latency',   label: t('flows.expectLatency') },
        ];
        var currentKind = assertion.kind || 'body-path';
        for (var ki = 0; ki < kindEntries.length; ki++) {
            var kopt = el('option', { value: kindEntries[ki].value, textContent: kindEntries[ki].label });
            if (kindEntries[ki].value === currentKind) markSelected(kopt);
            kindSel.appendChild(kopt);
        }
        row.appendChild(kindSel);

        // Target field — meaningful only for header + body-path. Hidden
        // for status / body-text / latency so the row stays compact.
        if (currentKind === 'header' || currentKind === 'body-path') {
            row.appendChild(el('input', {
                type: 'text', className: 'bowire-flow-field-input bowire-flow-assertion-path',
                placeholder: currentKind === 'header' ? 'content-type' : '$.user.id',  // i18n-exempt: example values a user replaces, not prose
                value: assertion.target || '',
                spellcheck: 'false',
                onInput: function (e) {
                    node.assertions[idx].target = e.target.value;
                    // Keep .path in sync so legacy code paths still resolve.
                    node.assertions[idx].path = currentKind === 'header'
                        ? 'header:' + e.target.value  // i18n-exempt: a filter expression, not prose
                        : e.target.value;
                    persistFlows();
                },
            }));
        }

        var opSel = el('select', {
            className: 'bowire-flow-field-input bowire-flow-assertion-op',
            onChange: function (e) { node.assertions[idx].op = e.target.value; persistFlows(); render(); },
        });
        var opEntries = operatorEntriesForKind(currentKind);
        var currentOp = assertion.op || 'eq';
        for (var oi = 0; oi < opEntries.length; oi++) {
            var opt = el('option', { value: opEntries[oi].value, textContent: opEntries[oi].label });
            if (opEntries[oi].value === currentOp) markSelected(opt);
            opSel.appendChild(opt);
        }
        row.appendChild(opSel);

        // exists / not-exists / missing don't take a right-hand side.
        if (currentOp !== 'exists' && currentOp !== 'missing' && currentOp !== 'not-exists') {
            row.appendChild(el('input', {
                type: 'text', className: 'bowire-flow-field-input bowire-flow-assertion-value',
                placeholder: currentOp === 'regex' ? '^\\d+$' : 'expected',
                value: assertion.value == null ? '' : String(assertion.value),
                spellcheck: 'false',
                onInput: function (e) { node.assertions[idx].value = e.target.value; persistFlows(); },
            }));
        }

        row.appendChild(el('button', {
            className: 'bowire-flow-card-action-btn danger',
            title: t('flows.removeExpectation'),
            'aria-label': t('flows.removeExpectation'),
            innerHTML: svgIcon('trash'),
            onClick: function (e) {
                e.stopPropagation();
                node.assertions.splice(idx, 1);
                persistFlows();
                render();
            },
        }));
        return row;
    }

    /**
     * Snapshot-baseline editor (#171) — persisted as node.snapshot in the
     * shape FlowSnapshotConfig deserialises: { enabled, mode, ignore }.
     * Unchecked = no snapshot key at all, so flows stay byte-identical
     * until the operator opts in. Ignore paths are comma-separated in the
     * input, stored as an array.
     */
    // #1071 - the MCP App expectation of a step that calls a tool with an app:
    // the JSON-RPC method the app must send, the params it must contain, and
    // how long to wait.
    function renderAppExpectationEditor(node) {
        // The id keys the panel for morphdom: without it the panel is matched
        // by position, and a step that changes protocol hands this panel's
        // checkbox, with its handler, to whichever panel takes its place.
        var wrap = el('div', { id: 'bowire-flow-app-' + node.id, className: 'bowire-flow-assertions bowire-flow-app-expectation' });
        var on = !!node.app;
        wrap.appendChild(el('div', { className: 'bowire-flow-assertions-header' },
            el('label', { className: 'bowire-flow-assertions-title bowire-flow-toggle-title' },
                el('input', {
                    type: 'checkbox',
                    checked: on ? 'checked' : undefined,
                    onChange: function (e) {
                        if (e.target.checked) node.app = node.app || { method: 'tools/call', timeoutMs: 10000 };
                        else delete node.app;
                        persistFlows();
                        render();
                    }
                }),
                el('span', { textContent: t('flows.appExpectation') })),
            el('span', { className: 'bowire-flow-assertions-hint', textContent: t('flows.appExpectationHint') })));
        if (!on) return wrap;
        wrap.appendChild(flowField(t('flows.appMethod'), 'text', node.app.method || 'tools/call', function (v) {
            node.app.method = v.trim() || 'tools/call';
            persistFlows();
        }));
        wrap.appendChild(flowField(t('flows.appParams'), 'textarea',
            node.app.params === undefined || node.app.params === null ? '' : JSON.stringify(node.app.params, null, 2),
            function (v) {
                if (!v.trim()) { delete node.app.params; persistFlows(); return; }
                try { node.app.params = JSON.parse(v); persistFlows(); } catch (_) { /* kept until it parses */ }
            }));
        wrap.appendChild(flowField(t('flows.appTimeout'), 'number', String(node.app.timeoutMs || 10000), function (v) {
            node.app.timeoutMs = parseInt(v, 10) || 10000;
            persistFlows();
        }));
        return wrap;
    }

    // #1051 - a replay step: which recording (copied into the flow, so the
    // flow runs the same in bowire test), which frames of its streams, the
    // pace, and the server the sends go to.
    function renderReplayEditor(node) {
        var spec = node.replay = node.replay || { pace: 'original' };
        var wrap = el('div', { id: 'bowire-flow-replay-' + node.id, className: 'bowire-flow-replay-editor' });
        var recs = (typeof recordingsList !== 'undefined' && Array.isArray(recordingsList)) ? recordingsList : [];
        var options = [{ value: '', label: t('flows.replayPickRecording') }].concat(recs.map(function (r) {
            return { value: r.id, label: r.name + ' (' + ((r.steps || []).length) + ')' };
        }));
        wrap.appendChild(flowField(t('flows.replayRecording'), 'select', spec.recording ? spec.recording.id : '', function (v) {
            var rec = recs.find(function (r) { return r.id === v; });
            if (rec) spec.recording = replayableRecording(rec); else delete spec.recording;
            persistFlows();
            render();
        }, options));
        if (spec.recording && !recs.some(function (r) { return r.id === spec.recording.id; })) {
            wrap.appendChild(el('div', { className: 'bowire-flow-assertions-hint', textContent: t('flows.replayCopyHint', { name: spec.recording.name }) }));
        }
        wrap.appendChild(flowField(t('flows.replayFrom'), 'number', spec.from === undefined || spec.from === null ? '' : String(spec.from), function (v) {
            var n = parseInt(v, 10);
            if (isNaN(n)) delete spec.from; else spec.from = n;
            persistFlows();
        }));
        wrap.appendChild(flowField(t('flows.replayTo'), 'number', spec.to === undefined || spec.to === null ? '' : String(spec.to), function (v) {
            var n = parseInt(v, 10);
            if (isNaN(n)) delete spec.to; else spec.to = n;
            persistFlows();
        }));
        wrap.appendChild(flowField(t('flows.replayPace'), 'select', spec.pace === 'fast' ? 'fast' : 'original', function (v) {
            spec.pace = v;
            persistFlows();
        }, [{ value: 'original', label: t('flows.replayPaceOriginal') }, { value: 'fast', label: t('flows.replayPaceFast') }]));
        wrap.appendChild(flowField(t('flows.replayServerUrl'), 'text', spec.serverUrl || '', function (v) {
            if (v.trim()) spec.serverUrl = v.trim(); else delete spec.serverUrl;
            persistFlows();
        }));
        return wrap;
    }

    // A copy of a recording in the shape a recording file has: the browser
    // keeps a stream step's last frame as an object in `response`, where the
    // file (and bowire test reading this flow) has its text.
    function replayableRecording(rec) {
        var copy = JSON.parse(JSON.stringify(rec));
        (copy.steps || []).forEach(function (step) {
            ['response', 'body'].forEach(function (k) {
                if (step[k] !== null && step[k] !== undefined && typeof step[k] !== 'string') step[k] = JSON.stringify(step[k]);
            });
        });
        return copy;
    }

    // Every string inside a value with the flow's variables substituted.
    function substituteDeep(value) {
        if (typeof value === 'string') return substituteVars(value);
        if (Array.isArray(value)) return value.map(substituteDeep);
        if (value && typeof value === 'object') {
            var out = {};
            Object.keys(value).forEach(function (k) { out[k] = substituteDeep(value[k]); });
            return out;
        }
        return value;
    }

    // #1051 - play the step's recording back through the server's replay,
    // with the flow's variables substituted. Resolves to a step result.
    function executeFlowReplay(node) {
        var spec = node.replay || {};
        if (!spec.recording) return Promise.resolve({ pass: false, status: t('flows.replayNoRecording'), error: t('flows.replayNoRecording') });
        var body = substituteDeep(Object.assign({}, spec, { recording: replayableRecording(spec.recording) }));
        if (body.serverUrl === '') delete body.serverUrl;
        return fetch(config.prefix + '/api/flows/replay', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body)
        }).then(function (r) { return r.json(); }).then(function (out) {
            if (!out || typeof out.sent !== 'number') {
                var reason = (out && out.error) || '?';
                return { pass: false, status: t('flows.replayFailed', { reason: reason }), error: reason };
            }
            var status = t('flows.replaySent', { sent: out.sent, total: out.total })
                + (out.skipped ? ' \u00B7 ' + t('flows.replaySkipped', { count: out.skipped }) : '');
            return { pass: !!out.completed, status: status, durationMs: out.durationMs || 0, error: out.error || null };
        }).catch(function (err) {
            var reason = (err && err.message) || String(err);
            return { pass: false, status: t('flows.replayFailed', { reason: reason }), error: reason };
        });
    }

    // #1050 - a stream expectation's conditions as the editor shows them: one
    // per line, `path op value`, in the server's expectation shape.
    var STREAM_OPS = [
        ['>=', 'greater-than-or-equals'], ['<=', 'less-than-or-equals'], ['!=', 'not-equals'],
        ['=', 'equals'], ['<', 'less-than'], ['>', 'greater-than'],
        ['contains', 'contains'], ['matches', 'regex'], ['exists', 'exists']
    ];

    function streamConditionFromLine(line) {
        var text = line.trim();
        if (!text) return null;
        for (var i = 0; i < STREAM_OPS.length; i++) {
            var sym = STREAM_OPS[i][0];
            var word = /^[a-z]+$/.test(sym);
            var re = word ? new RegExp('^(\\S+)\\s+' + sym + '(?:\\s+(.*))?$') : null;
            var m = word ? re.exec(text) : null;
            if (!word) {
                var at = text.indexOf(sym);
                if (at > 0) m = [text, text.substring(0, at).trim(), text.substring(at + sym.length).trim()];
            }
            if (m) {
                var cond = { kind: 'body-path', operator: STREAM_OPS[i][1], target: m[1] };
                if (STREAM_OPS[i][1] !== 'exists') cond.expected = (m[2] || '').trim();
                return cond;
            }
        }
        return { kind: 'body-path', operator: 'exists', target: text };
    }

    function streamConditionToLine(c) {
        for (var i = 0; i < STREAM_OPS.length; i++) {
            if (STREAM_OPS[i][1] === c.operator) {
                return c.operator === 'exists' ? (c.target + ' exists') : (c.target + ' ' + STREAM_OPS[i][0] + ' ' + (c.expected || ''));
            }
        }
        return c.target || '';
    }

    function streamConditionLines(stream) {
        var list = stream.sequence && stream.sequence.length
            ? stream.sequence.map(function (entry) { return (entry || [])[0]; })
            : (stream.match || []);
        return list.filter(Boolean).map(streamConditionToLine).join('\n');
    }

    // #1050 - what a step expects on a stream after its call: the stream
    // (protocol and server default to the step's), the conditions a frame
    // meets, how many, or that they come in order, and how long to wait.
    function renderStreamExpectationEditor(node) {
        // Keyed for morphdom, like the app panel above it.
        var wrap = el('div', { id: 'bowire-flow-stream-' + node.id, className: 'bowire-flow-assertions bowire-flow-stream-expectation' });
        var on = !!node.stream;
        wrap.appendChild(el('div', { className: 'bowire-flow-assertions-header' },
            el('label', { className: 'bowire-flow-assertions-title bowire-flow-toggle-title' },
                el('input', {
                    type: 'checkbox',
                    checked: on ? 'checked' : undefined,
                    onChange: function (e) {
                        if (e.target.checked) node.stream = node.stream || { method: '', match: [], count: 1, timeoutMs: 10000 };
                        else delete node.stream;
                        persistFlows();
                        render();
                    }
                }),
                el('span', { textContent: t('flows.streamExpectation') })),
            el('span', { className: 'bowire-flow-assertions-hint', textContent: t('flows.streamExpectationHint') })));
        if (!on) return wrap;
        var stream = node.stream;
        wrap.appendChild(flowField(t('flows.streamMethod'), 'text', stream.method || '', function (v) {
            stream.method = v.trim();
            persistFlows();
        }));
        wrap.appendChild(flowField(t('flows.streamProtocol'), 'text', stream.protocol || '', function (v) {
            if (v.trim()) stream.protocol = v.trim(); else delete stream.protocol;
            persistFlows();
        }));
        wrap.appendChild(flowField(t('flows.streamServerUrl'), 'text', stream.serverUrl || '', function (v) {
            if (v.trim()) stream.serverUrl = v.trim(); else delete stream.serverUrl;
            persistFlows();
        }));
        var ordered = !!(stream.sequence && stream.sequence.length);
        var setConditions = function (text, inOrder) {
            var conds = String(text || '').split(/\r?\n/).map(streamConditionFromLine).filter(Boolean);
            if (inOrder) {
                stream.sequence = conds.map(function (c) { return [c]; });
                delete stream.match;
            } else {
                stream.match = conds;
                delete stream.sequence;
            }
            persistFlows();
        };
        var conditionsText = streamConditionLines(stream);
        wrap.appendChild(flowField(t('flows.streamConditions'), 'textarea', conditionsText, function (v) {
            conditionsText = v;
            setConditions(v, ordered);
        }));
        wrap.appendChild(el('label', { className: 'bowire-flow-field bowire-flow-stream-ordered' },
            el('input', {
                type: 'checkbox',
                checked: ordered ? 'checked' : undefined,
                onChange: function (e) {
                    ordered = !!e.target.checked;
                    setConditions(conditionsText, ordered);
                    render();
                }
            }),
            el('span', { textContent: t('flows.streamInOrder') })));
        if (!ordered) {
            wrap.appendChild(flowField(t('flows.streamCount'), 'number', String(stream.count || 1), function (v) {
                stream.count = Math.max(1, parseInt(v, 10) || 1);
                persistFlows();
            }));
        }
        wrap.appendChild(flowField(t('flows.streamTimeout'), 'number', String(stream.timeoutMs || 10000), function (v) {
            stream.timeoutMs = parseInt(v, 10) || 10000;
            persistFlows();
        }));
        return wrap;
    }

    // #1050 - open the step's stream before its call. Resolves to the watch id,
    // or to an assertion row saying why the stream could not be subscribed.
    function openFlowStream(node) {
        var stream = node.stream;
        return fetch(config.prefix + '/api/flows/stream-watch', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                protocol: stream.protocol || node.protocol || null,
                serverUrl: substituteVars(stream.serverUrl || node.serverUrl || ''),
                service: stream.service || '',
                method: substituteVars(stream.method || ''),
                body: stream.body ? substituteVars(stream.body) : null
            })
        }).then(function (r) { return r.json(); }).then(function (opened) {
            if (opened && opened.id) return { id: opened.id };
            return { row: streamRow(stream, false, '', t('flows.streamFailed', { reason: (opened && opened.error) || '?' })) };
        }).catch(function (err) {
            return { row: streamRow(stream, false, '', t('flows.streamFailed', { reason: (err && err.message) || String(err) })) };
        });
    }

    // #1050 - after the call: did the expected frames arrive? Ends the watch.
    function awaitFlowStream(node, watchId) {
        var stream = node.stream;
        return fetch(config.prefix + '/api/flows/stream-watch/' + encodeURIComponent(watchId) + '/await', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(stream)
        }).then(function (r) { return r.json(); }).then(function (outcome) {
            if (outcome && outcome.error) return streamRow(stream, false, '', t('flows.streamFailed', { reason: outcome.error }));
            return streamRow(stream, !!outcome.passed, outcome.actual || '', outcome.message || '', outcome.expected);
        }).catch(function (err) {
            return streamRow(stream, false, '', t('flows.streamFailed', { reason: (err && err.message) || String(err) }));
        });
    }

    function dropFlowStream(watchId) {
        fetch(config.prefix + '/api/flows/stream-watch/' + encodeURIComponent(watchId), { method: 'DELETE' }).catch(function () { return null; });
    }

    function streamRow(stream, pass, actual, detail, expected) {
        return { path: 'stream', op: 'receives', expected: expected || (stream.method || ''), actual: actual, pass: pass, detail: detail };
    }

    // #1071 - run a step's MCP App in this browser: a session with the call's
    // input and result, the harness shown in a panel above the page, and a
    // wait for the expected message. Resolves to an assertion row.
    function runFlowApp(node, args, result) {
        var app = node.app;
        var expected = app.method + (app.params ? ' ' + JSON.stringify(app.params) : '');
        var panel = null;
        return fetch(config.prefix + '/api/ui/mcp-apps/sessions', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ tool: node.method, serverUrl: node.serverUrl || '', arguments: args, result: result })
        }).then(function (r) { return r.json(); }).then(function (session) {
            if (!session || !session.id) throw new Error((session && session.error) || 'no session');
            panel = el('div', { className: 'bowire-flow-app-run', role: 'dialog', 'aria-label': t('flows.appRunning', { tool: node.method }) },
                el('div', { className: 'bowire-flow-app-run-head', textContent: t('flows.appRunning', { tool: node.method }) }),
                el('iframe', { className: 'bowire-flow-app-run-frame', src: config.prefix + session.url.replace(/^.*?\/api\//, '/api/'),
                    title: t('flows.appRunning', { tool: node.method }) }));
            document.body.appendChild(panel);
            return fetch(config.prefix + '/api/ui/mcp-apps/sessions/' + encodeURIComponent(session.id) + '/expect', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ method: app.method, params: app.params === undefined ? null : app.params, timeoutMs: app.timeoutMs || 10000 })
            }).then(function (r) { return r.json(); }).then(function (outcome) {
                fetch(config.prefix + '/api/ui/mcp-apps/sessions/' + encodeURIComponent(session.id), { method: 'DELETE' }).catch(function () { return null; });
                return outcome;
            });
        }).then(function (outcome) {
            var sent = (outcome.sent || []).map(function (m) { return (m && m.method) || 'response'; });  // i18n-exempt: the JSON-RPC term for a message without a method
            var pass = !!outcome.matched;
            return {
                path: 'app', op: 'sends', expected: expected,
                actual: pass ? JSON.stringify(outcome.message) : (outcome.error || sent.join(', ')),
                pass: pass,
                detail: pass ? t('flows.appSent', { method: app.method })
                    : (outcome.error ? t('flows.appFailed', { reason: outcome.error })
                        : t('flows.appNotSent', { expected: expected, sent: sent.length ? sent.join(', ') : t('flows.appSentNothing') }))
            };
        }).catch(function (err) {
            return { path: 'app', op: 'sends', expected: expected, actual: '', pass: false,
                detail: t('flows.appFailed', { reason: (err && err.message) || String(err) }) };
        }).then(function (row) {
            if (panel && panel.parentNode) panel.parentNode.removeChild(panel);
            return row;
        });
    }

    function renderSnapshotEditor(node) {
        var wrap = el('div', { className: 'bowire-flow-assertions' });
        var enabled = !!(node.snapshot && node.snapshot.enabled !== false);
        var hasConfig = !!node.snapshot;

        var header = el('div', { className: 'bowire-flow-assertions-header' },
            el('label', { className: 'bowire-flow-assertions-title bowire-flow-toggle-title' },
                el('input', {
                    type: 'checkbox',
                    checked: hasConfig && enabled ? 'checked' : undefined,
                    onChange: function (e) {
                        if (e.target.checked) {
                            if (!node.snapshot) node.snapshot = { mode: 'exact', ignore: [] };
                            node.snapshot.enabled = true;
                        } else if (node.snapshot) {
                            node.snapshot.enabled = false;
                        }
                        persistFlows();
                        render();
                    },
                }),
                el('span', { textContent: t('flows.snapshot') })
            ),
            el('span', { className: 'bowire-flow-assertions-hint', textContent: t('flows.snapshotHint') })
        );
        wrap.appendChild(header);

        if (!hasConfig || !enabled) return wrap;

        wrap.appendChild(flowField(t('bench.mode'), 'select', node.snapshot.mode || 'exact', function (v) {
            node.snapshot.mode = v;
            persistFlows();
        }, [
            { value: 'exact', label: t('flows.snapshotExact') },
            { value: 'structural', label: t('flows.snapshotStructural') },
        ]));
        wrap.appendChild(flowField(t('flows.fieldIgnorePaths'), 'text',
            Array.isArray(node.snapshot.ignore) ? node.snapshot.ignore.join(', ') : '',
            function (v) {
                node.snapshot.ignore = v.split(',')
                    .map(function (x) { return x.trim(); })
                    .filter(function (x) { return x.length > 0; });
                persistFlows();
            }));
        wrap.appendChild(el('div', { className: 'bowire-flow-assertions-empty',
            textContent: t('flows.snapshotDynamicHint') }));
        return wrap;
    }

    /**
     * Data-driven rows editor (#174) — persisted as node.data in the
     * shape FlowDataSource deserialises: exactly one of { inline },
     * { csv }, { generator }, plus optional labelColumn. Source 'None'
     * deletes the key so unparameterised flows stay unchanged. The
     * inline textarea only persists on VALID JSON — keystrokes through
     * an invalid intermediate state keep the last good rows.
     */
    function renderDataEditor(node) {
        var wrap = el('div', { className: 'bowire-flow-assertions' });
        var source = !node.data ? 'none'
            : node.data.csv ? 'csv'
            : node.data.generator ? 'generator'
            : 'inline';

        wrap.appendChild(el('div', { className: 'bowire-flow-assertions-header' },
            el('span', { className: 'bowire-flow-assertions-title', textContent: t('flows.dataRows') }),
            el('span', { className: 'bowire-flow-assertions-hint', textContent: t('flows.dataRowsHint') })
        ));

        wrap.appendChild(flowField(t('flows.fieldSource'), 'select', source, function (v) {
            if (v === 'none') {
                delete node.data;
            } else if (v === 'inline') {
                node.data = { inline: [{}] };
            } else if (v === 'csv') {
                node.data = { csv: 'fixtures/data.csv' };
            } else {
                node.data = { generator: { kind: 'range', var: 'i', from: 1, to: 10 } };
            }
            persistFlows();
            render();
        }, [
            { value: 'none', label: t('rb.auth.none') },
            { value: 'inline', label: t('flows.dataInline') },
            { value: 'csv', label: t('flows.dataCsv') },
            { value: 'generator', label: t('flows.dataGenerator') },
        ]));

        if (source === 'none') return wrap;

        if (source === 'inline') {
            wrap.appendChild(flowField(t('flows.fieldRows'), 'textarea',
                JSON.stringify(node.data.inline || [], null, 2),
                function (v) {
                    try {
                        var parsed = JSON.parse(v);
                        if (Array.isArray(parsed)) {
                            node.data.inline = parsed;
                            persistFlows();
                        }
                    } catch (err) { /* mid-edit invalid JSON — keep last good rows */ }
                }));
        } else if (source === 'csv') {
            wrap.appendChild(flowField(t('flows.fieldCsvPath'), 'text', node.data.csv || '', function (v) {
                node.data.csv = v;
                persistFlows();
            }));
            wrap.appendChild(el('div', { className: 'bowire-flow-assertions-empty',
                textContent: t('flows.csvHint') }));
        } else {
            var gen = node.data.generator;
            wrap.appendChild(flowField(t('flows.fieldKind'), 'select', gen.kind || 'range', function (v) {
                node.data.generator = v === 'range'
                    ? { kind: 'range', var: gen.var || 'i', from: 1, to: 10 }
                    : { kind: 'random', var: gen.var || 'value', count: 5, seed: 42, min: 0, max: 100 };
                persistFlows();
                render();
            }, [
                { value: 'range', label: t('flows.genRange') },
                { value: 'random', label: t('flows.genRandom') },
            ]));
            wrap.appendChild(flowField(t('env.variable'), 'text', gen.var || '', function (v) {
                gen.var = v; persistFlows();
            }));
            if ((gen.kind || 'range') === 'range') {
                wrap.appendChild(flowField(t('flows.fieldFrom'), 'number', String(gen.from != null ? gen.from : 1), function (v) {
                    gen.from = parseInt(v, 10) || 0; persistFlows();
                }));
                wrap.appendChild(flowField(t('flows.fieldTo'), 'number', String(gen.to != null ? gen.to : 10), function (v) {
                    gen.to = parseInt(v, 10) || 0; persistFlows();
                }));
            } else {
                wrap.appendChild(flowField(t('flows.fieldCount'), 'number', String(gen.count || 5), function (v) {
                    gen.count = parseInt(v, 10) || 1; persistFlows();
                }));
                wrap.appendChild(flowField(t('flows.fieldSeed'), 'number', String(gen.seed || 0), function (v) {
                    gen.seed = parseInt(v, 10) || 0; persistFlows();
                }));
                wrap.appendChild(flowField(t('flows.fieldMin'), 'number', String(gen.min || 0), function (v) {
                    gen.min = parseInt(v, 10) || 0; persistFlows();
                }));
                wrap.appendChild(flowField(t('flows.fieldMax'), 'number', String(gen.max != null ? gen.max : 100), function (v) {
                    gen.max = parseInt(v, 10) || 0; persistFlows();
                }));
            }
        }

        if (source === 'inline' || source === 'csv') {
            wrap.appendChild(flowField(t('flows.fieldLabelColumn'), 'text', node.data.labelColumn || '', function (v) {
                if (v) node.data.labelColumn = v; else delete node.data.labelColumn;
                persistFlows();
            }));
        }
        return wrap;
    }

    function operatorEntriesForKind(kind) {
        // Pin the operator menu to what makes sense per kind so users
        // don't generate "header > 500" rows that can't pass.
        if (kind === 'latency') {
            return [
                { value: 'lt',  label: '<' },
                { value: 'lte', label: '<=' },
                { value: 'gt',  label: '>' },
                { value: 'gte', label: '>=' },
                { value: 'eq',  label: '==' },
            ];
        }
        if (kind === 'body-text') {
            return [
                { value: 'contains', label: 'contains' },
                { value: 'regex',    label: 'matches' },
                { value: 'eq',       label: '==' },
                { value: 'neq',      label: '!=' },
                { value: 'exists',   label: 'exists' },
                { value: 'missing',  label: 'missing' },
            ];
        }
        if (kind === 'header') {
            return [
                { value: 'eq',       label: '==' },
                { value: 'neq',      label: '!=' },
                { value: 'contains', label: 'contains' },
                { value: 'regex',    label: 'matches' },
                { value: 'exists',   label: 'exists' },
                { value: 'missing',  label: 'missing' },
            ];
        }
        // status / body-path get the full mixed menu.
        return [
            { value: 'eq',       label: '==' },
            { value: 'neq',      label: '!=' },
            { value: 'gt',       label: '>' },
            { value: 'gte',      label: '>=' },
            { value: 'lt',       label: '<' },
            { value: 'lte',      label: '<=' },
            { value: 'contains', label: 'contains' },
            { value: 'regex',    label: 'matches' },
            { value: 'exists',   label: 'exists' },
            { value: 'missing',  label: 'missing' },
        ];
    }

    function isStringOp(op) {
        return op === 'eq' || op === 'neq' || op === 'contains' || op === 'regex' || op === 'exists' || op === 'missing';
    }
    function isNumericOp(op) {
        return op === 'lt' || op === 'lte' || op === 'gt' || op === 'gte' || op === 'eq';
    }

    function createSvgConnector() {
        var ns = 'http://www.w3.org/2000/svg';
        var svg = document.createElementNS(ns, 'svg');
        svg.setAttribute('width', '2');
        svg.setAttribute('height', '24');
        svg.setAttribute('viewBox', '0 0 2 24');
        svg.setAttribute('class', 'bowire-flow-svg-connector');
        var line = document.createElementNS(ns, 'line');
        line.setAttribute('x1', '1'); line.setAttribute('y1', '0');
        line.setAttribute('x2', '1'); line.setAttribute('y2', '24');
        line.setAttribute('stroke', 'var(--bowire-border)');
        line.setAttribute('stroke-width', '2');
        line.setAttribute('stroke-dasharray', '4 3');
        svg.appendChild(line);
        return svg;
    }

    // #306 / #314 — Flows owns its full sidebar shell + main container
    // now (moved off the thin core wrappers), and registers both on the
    // rail-renderer seam. Core's render-sidebar.js / render-main.js
    // resolve these by the descriptor's Sidebar/MainPaneRendererKey
    // instead of a hardcoded arm — core stops naming 'flows'.
    function renderFlowsSidebar() {
        var sidebar = el('div', { id: 'bowire-sidebar', className: 'bowire-sidebar bowire-sidebar-mode' });
        var list = el('div', { id: 'bowire-sidebar-list-flows', className: 'bowire-service-list' });
        renderFlowsListInto(list);
        sidebar.appendChild(list);
        return sidebar;
    }
    function renderFlowsMain() {
        // Morphdom-keyed id — changes with the selected flow so the pane
        // re-mounts cleanly on flow switch (mirrors the id core computed
        // in mainViewKey before the cut-over).
        var selId = (typeof flowEditorSelectedId !== 'undefined' ? (flowEditorSelectedId || 'none') : 'none');
        var main = el('div', { id: 'bowire-main-flows-' + selId, className: 'bowire-main' });
        main.appendChild(renderFlowCanvas());
        return main;
    }
    if (typeof window !== 'undefined') {
        window.__bowireRailRenderers = window.__bowireRailRenderers || {};
        window.__bowireRailRenderers.flowsSidebar = renderFlowsSidebar;
        window.__bowireRailRenderers.flowsMain = renderFlowsMain;
    }

