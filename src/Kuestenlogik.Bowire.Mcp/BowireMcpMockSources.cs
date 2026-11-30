// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Mocking;

namespace Kuestenlogik.Bowire.Mcp;

/// <summary>
/// The plugins' mock contributions a host hands to <c>bowire.mock.start</c>
/// (#1105): schema sources (OpenAPI, protobuf, GraphQL → a recording), live
/// schema handlers and hosting extensions, the same three
/// <c>bowire mock --schema</c> passes to the mock. Register one in the
/// container; without it the tool starts recording mocks only.
/// </summary>
/// <param name="SchemaSources">Turn a schema file into a recording, by kind.</param>
/// <param name="LiveSchemaHandlers">Answer a schema kind per request (GraphQL).</param>
/// <param name="HostingExtensions">Services and endpoints a schema mock needs (gRPC reflection, the schema document).</param>
/// <param name="AuthRecordings">
/// Resolves an <c>authRecordingId</c> in a <c>mockConfig</c>'s auth block to its
/// credential (#1103); null leaves such a configuration refused.
/// </param>
public sealed record BowireMcpMockSources(
    IReadOnlyList<IBowireMockSchemaSource> SchemaSources,
    IReadOnlyList<IBowireMockLiveSchemaHandler> LiveSchemaHandlers,
    IReadOnlyList<IBowireMockHostingExtension> HostingExtensions,
    Kuestenlogik.Bowire.Mock.Management.IAuthRecordingResolver? AuthRecordings = null);
