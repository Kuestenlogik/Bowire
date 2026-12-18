// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using NATS.Client.Core;

namespace Kuestenlogik.Bowire.IntegrationTests.Nats;

/// <summary>
/// #1178 — the fixture hands over a server that has already answered a
/// JetStream API request, so no test's request is the one that makes Go load
/// the local time zone.
/// </summary>
/// <remarks>
/// A class of its own with a fixture of its own: the server's account info
/// counts the JetStream API requests made before it, and only here is the
/// first request of the class also the first one a test makes against this
/// server.
/// </remarks>
public sealed class NatsServerFixtureWarmUpTests : IClassFixture<NatsServerFixture>
{
    private readonly NatsServerFixture _broker;

    public NatsServerFixtureWarmUpTests(NatsServerFixture broker) => _broker = broker;

    [Fact]
    public async Task The_Server_Has_Answered_A_JetStream_Api_Request_Before_The_First_Test()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await NatsTestConnection.ConnectAsync(_broker.ServerUrl);

        var reply = await connection.RequestAsync<byte[]>(
            "$JS.API.INFO",
            replyOpts: new NatsSubOpts { Timeout = NatsTestConnection.DeadAfter },
            cancellationToken: ct);

        // "api.total" is the number of JetStream API requests the account
        // made before this one: the fixture's warm-up.
        using var info = JsonDocument.Parse(reply.Data);
        var before = info.RootElement.GetProperty("api").GetProperty("total").GetInt64();
        Assert.True(before >= 1, $"No JetStream API request reached the server before the test's (api.total = {before}).");
    }
}
