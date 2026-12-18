// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// #1226: how a module gives the workbench assistant tools: keyed
/// <c>Microsoft.Extensions.AI.AITool</c> services the assistant adds to a chat.
/// </summary>
public static class BowireAssistantTools
{
    /// <summary>
    /// Tools that act on a target. The assistant offers them only while the person
    /// chatting has switched on AI invokes in the drawer, as it does its own invoke.
    /// </summary>
    public const string WriteSideKey = "bowire.assistant.write-side";
}
