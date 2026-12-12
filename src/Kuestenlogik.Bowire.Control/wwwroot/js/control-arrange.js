// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1204 — moving elements on the deck while designing: drag an element's
// handle onto another element (it sits before that one), onto the end of a
// row or onto a group (a row of its own), or move it with the arrow keys.
// Where it lands is written to its group, row and column, as if edited in
// the Elements tab. Handlers read what they act on from data- attributes at
// event time: morphdom keeps a node and the listeners it was first drawn with.

function bowireControlElementById(id) {
    var list = bowireControl.elements;
    for (var i = 0; i < list.length; i++) if (list[i].id === id) return list[i];
    return null;
}

/** A group's rows as lists of element ids, in the order the deck draws them. */
function bowireControlRowsOf(group) {
    var layout = bowireControlLayout(bowireControl.elements);
    for (var i = 0; i < layout.length; i++) {
        if (layout[i].name === group) return layout[i].rows.map(function (r) { return r.map(function (e) { return e.id; }); });
    }
    return [];
}

/** Writes the rows back as group, row and column; a row left empty is gone. */
function bowireControlNumberRows(group, rows) {
    rows.filter(function (r) { return r.length; }).forEach(function (r, i) {
        r.forEach(function (id, j) {
            var e = bowireControlElementById(id);
            e.group = group;
            e.row = i + 1;
            e.column = j + 1;
        });
    });
}

/**
 * Moves an element. target: {before} to sit before another element, in its
 * group and row; or {group, row} for the end of that row (1-based), a row
 * past the last or none starting a row of its own at the group's end.
 * Returns whether anything moved.
 */
function bowireControlMoveElement(id, target) {
    var e = bowireControlElementById(id);
    if (!e || !target || target.before === id) return false;
    var to;
    var row;
    if (target.before) {
        var over = bowireControlElementById(target.before);
        if (!over) return false;
        to = (over.group || '').trim();
        var find = bowireControlRowsOf(to);
        for (var r = 0; r < find.length; r++) if (find[r].indexOf(target.before) >= 0) row = r + 1;
    } else {
        to = (target.group || '').trim();
        row = target.row;
    }
    var from = (e.group || '').trim();
    // The source keeps its emptied row in place, so the target's row numbers still count from the same rows.
    var source = bowireControlRowsOf(from).map(function (ids) { return ids.filter(function (x) { return x !== id; }); });
    var rows = from === to ? source : bowireControlRowsOf(to);
    var at = row > 0 && row <= rows.length ? row - 1 : rows.length;
    if (at === rows.length) rows.push([]);
    var before = target.before ? rows[at].indexOf(target.before) : -1;
    if (before < 0) rows[at].push(id); else rows[at].splice(before, 0, id);
    if (from !== to) bowireControlNumberRows(from, source);
    bowireControlNumberRows(to, rows);
    return true;
}

/** The arrow keys: left and right within the row, up and down to the end of the row above or below (below the last, a new row). */
function bowireControlNudge(id, key) {
    var e = bowireControlElementById(id);
    if (!e) return false;
    var group = (e.group || '').trim();
    var rows = bowireControlRowsOf(group);
    for (var r = 0; r < rows.length; r++) {
        var c = rows[r].indexOf(id);
        if (c < 0) continue;
        if (key === 'ArrowLeft') return c > 0 && bowireControlMoveElement(id, { before: rows[r][c - 1] });
        if (key === 'ArrowRight') {
            if (c >= rows[r].length - 1) return false;
            return c + 2 < rows[r].length
                ? bowireControlMoveElement(id, { before: rows[r][c + 2] })
                : bowireControlMoveElement(id, { group: group, row: r + 1 });
        }
        if (key === 'ArrowUp') return r > 0 && bowireControlMoveElement(id, { group: group, row: r });
        if (key === 'ArrowDown') return bowireControlMoveElement(id, { group: group, row: r + 2 });
        return false;
    }
    return false;
}

function bowireControlDropped(ev) {
    ev.preventDefault();
    if (ev.stopPropagation) ev.stopPropagation();
    return ev.dataTransfer ? ev.dataTransfer.getData('text/plain') : '';
}

function bowireControlAllowDrop(ev) {
    ev.preventDefault();
    if (ev.dataTransfer) ev.dataTransfer.dropEffect = 'move';
}

/**
 * While designing, an element on the deck carries a grip in its corner that
 * drags it and takes the arrow keys when focused; the whole element takes a
 * drop. The element itself stays usable, so a map takes waypoints (#1206);
 * control is never taken while designing, so moving a stick sends nothing.
 */
function bowireControlPlaceable(element, node) {
    if (!bowireControl.designing) return node;
    var name = element.label || element.id;
    return el('div', {
        className: 'bowire-control-place', 'data-element': element.id,
        onDragOver: bowireControlAllowDrop,
        onDrop: function (ev) {
            var moved = bowireControlDropped(ev);
            if (bowireControlMoveElement(moved, { before: ev.currentTarget.getAttribute('data-element') })) render();
        },
    }, [node, el('div', {
        id: 'bowire-control-handle-' + element.id, className: 'bowire-control-design-handle', 'data-element': element.id,
        draggable: 'true', tabIndex: 0, role: 'button',
        'aria-label': t('control.moveElement', { name: name }), title: t('control.moveElement', { name: name }),
        onDragStart: function (ev) {
            ev.dataTransfer.setData('text/plain', ev.currentTarget.getAttribute('data-element'));
            ev.dataTransfer.effectAllowed = 'move';
        },
        onKeyDown: function (ev) {
            if (!bowireControlNudge(ev.currentTarget.getAttribute('data-element'), ev.key)) return;
            ev.preventDefault();
            render();
        },
    }, '\u283F')]);
}

/** While designing, a row takes a drop at its end, a group one as a row of its own. */
function bowireControlDropTarget(attrs, group, row) {
    if (!bowireControl.designing) return attrs;
    attrs['data-group'] = group;
    if (row) attrs['data-row'] = String(row);
    attrs.onDragOver = bowireControlAllowDrop;
    attrs.onDrop = function (ev) {
        var moved = bowireControlDropped(ev);
        var at = ev.currentTarget.getAttribute('data-row');
        if (bowireControlMoveElement(moved, { group: ev.currentTarget.getAttribute('data-group') || '', row: at ? Number(at) : 0 })) render();
    };
    return attrs;
}
