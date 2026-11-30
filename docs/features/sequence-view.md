---
title: Sequence view
summary: 'Draws a stream as a sequence diagram: lifelines per party, an arrow per message, requests paired with their replies and the time between them.'
---

# Sequence view

A stream in the workbench is a list of frames. When the frames are messages between parties (actors, MQTT clients and topics, Kafka producers and consumers, SignalR hubs), the list hides the conversation: who talks to whom, which reply answers which request, where the time goes. The **sequence view** draws it. It is a [UI extension](extensions.md) in the `Kuestenlogik.Bowire.Sequence` package. The workbench bundle includes it, so the standalone Tool has it out of the box.

## When it appears

The view mounts on a stream whose frames name a sender and a recipient in the same object. Four semantic kinds describe a message, and only the first two are needed:

| Kind | Meaning |
|---|---|
| `message.sender` | who sent the message |
| `message.recipient` | whom it is for |
| `message.correlation` | a value a request and its reply share |
| `message.role` | `request` (or `ask`), `reply` (or `response`) |

The view also uses a `timeseries.timestamp` in the same object, if there is one. Without it, the view uses the time each frame arrived.

The kinds come from three places, like every [frame semantic](../architecture/frame-semantics-framework.md):

1. **The plugin** names them in its schema hints. The Akka.NET tap does so for `Tap/MonitorMessages`: `Sender`, `Recipient`, `CorrelationId`, `Role` and `Timestamp`.
2. **The built-in detector** looks at the first frames of a stream. It recognises an object with exactly one `sender` or `from` and exactly one `recipient`, `receiver` or `to`, both non-empty strings. In that object it also picks up a `correlationId` and a `role`. A correlation that appears only later, such as an ask's, is something only the plugin can name.
3. **You**: right-click a field in the response and choose its semantic.

A recorded stream draws too: the **play** button of a streaming step in the Recordings rail shows its frames in the response pane, and the view draws them with the recording's times ([#1095](https://github.com/Kuestenlogik/Bowire/issues/1095), see [recordings](recording.md#show-a-recorded-stream)).

## Reading it

- **Lifelines**: one per party, in the order the parties first appear. Each lifeline is headed by its short name, and hovering shows the full name: an actor path from its root, or the last two segments of a long one.
- **Arrows**: one per message, from sender to recipient, labelled with the message's type where the frame names one (`MessageType`, `type`). A message to itself is a small loop.
- **Replies**: the arrow is dashed in the accent colour and shows the time since its request (`↩ 12 ms`). Messages to dead letters are red.
- **Time**: the left column shows each message's offset from the first.
- **Hover** shows sender, recipient, type, correlation and reply time.

Frames selected in the frame list are highlighted in the view.

## Working with it

- **Pause** freezes the drawing while the stream runs on. The counter keeps counting. **Resume** catches up and follows the newest message again.
- **Scrolling** up stops following. Scrolling back to the end follows again.
- **− / +** change the row height.
- **Parties**: the chips in the toolbar hide or show a party, together with every message to or from it.
- The view keeps the last 20 000 messages, and only the rows in sight are drawn, so a long stream stays responsive.

The view opens beside the frame list. The layout toggle in its header turns it into a tab next to the JSON instead, as with every viewer.
