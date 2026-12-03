---
title: Topology view
summary: 'Draws the nodes of a cluster, a broker or a set of sidecars and the connections between them, coloured by status and redrawn with every frame.'
---

# Topology view

Several protocols describe a topology: an Akka cluster's members, a Kafka or NATS cluster's brokers, the sidecars a host talks to. As JSON it is a list of nodes. The **topology view** draws it as a graph, so you can see at a glance what is connected to what and what is unreachable. It is a [UI extension](extensions.md) in the `Kuestenlogik.Bowire.Topology` package. The workbench bundle includes it, so the standalone Tool has it out of the box.

## When it appears

The view mounts on a field of the semantic kind `topology.graph`. The field holds an object with `nodes` and, optionally, `edges`:

```json
{
  "topology": {
    "nodes": [
      { "id": "akka.tcp://Harbor@10.0.0.1:4053", "label": "node-1", "status": "Up",
        "roles": ["seed", "leader"], "detail": "v1.4.2",
        "actions": [ { "label": "Watch events", "protocol": "akka", "service": "Cluster",
                       "method": "Events", "body": "{\"node\":\"akka.tcp://Harbor@10.0.0.1:4053\"}" } ] },
      { "id": "akka.tcp://Harbor@10.0.0.2:4053", "label": "node-2", "status": "Unreachable" }
    ],
    "edges": [
      { "from": "akka.tcp://Harbor@10.0.0.1:4053", "to": "akka.tcp://Harbor@10.0.0.2:4053", "status": "unreachable" }
    ]
  }
}
```

| Field | Meaning |
|---|---|
| `nodes[].id` | names the node across frames; required and unique |
| `nodes[].label` | what to show, when not the id |
| `nodes[].status` | its state, in the protocol's own words |
| `nodes[].roles` | roles or tags shown beside it |
| `nodes[].detail` | one more line, shown when the node is picked |
| `nodes[].actions` | calls scoped to the node: `label`, `service`, `method`, optional `protocol` and `body` (JSON text) |
| `edges[].from`, `edges[].to` | the ids of the nodes it connects |
| `edges[].status` | its state; `unreachable` when `from` cannot reach `to` |
| `edges[].label` | what to show on it |

Every frame carries the whole picture, not a change to the previous one.

The kind comes from three places, like every [frame semantic](../architecture/frame-semantics-framework.md):

1. **The plugin** writes the shape with `BowireTopology.ToJson()` (namespace `Kuestenlogik.Bowire.Topology`), from a unary call or a stream that sends a new picture on every change.
2. **The built-in detector** recognises a field named `topology` (any case) whose `nodes` are objects with a string `id`.
3. **You**: right-click a field in the response and choose its semantic.

## Reading it

- **Nodes** sit on a circle. A node keeps its place while it stays, so a change of status does not reshuffle the picture. A new node takes the place a departed one left.
- **Health** is told by colour and shape, in light and dark:
  - green: `up`, `ok`, `online`, `healthy`, `running`, `ready`, `connected`;
  - amber: `joining`, `weakly-up`, `leaving`, `exiting`, `starting`, `draining`, `degraded`;
  - red, dashed with a cross: `unreachable`, `down`, `removed`, `offline`, `failed`, `stopped`;
  - grey: any other word, shown as it is.
- **Edges** follow the same colours. A broken edge is red and dashed.
- **The bar** counts the nodes, the ones down or unreachable, the ones joining or leaving, and the broken connections.

## Working with it

Click a node, or focus it and press Enter, to see its id, status, roles and detail. Its actions are buttons: each opens the method in a new tab with the request filled in, and you run it. Click the node again or the × to close the panel.

The view opens beside the frame list. The layout toggle in its header turns it into a tab next to the JSON instead, as with every viewer.
