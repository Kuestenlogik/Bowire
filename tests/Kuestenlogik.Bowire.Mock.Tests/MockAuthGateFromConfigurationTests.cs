// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Mock.Management;
using Kuestenlogik.Bowire.Mocking;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>#1103 — the gate a configuration's auth block asks for, as a CLI or MCP start builds it.</summary>
public sealed class MockAuthGateFromConfigurationTests
{
    private sealed class Store(params (string Id, string Credential)[] recordings) : IAuthRecordingResolver
    {
        public MockAuthResolution? TryResolve(string authRecordingId, string? workspaceId) =>
            recordings.Where(r => r.Id == authRecordingId).Select(r => new MockAuthResolution(r.Credential, "bearer")).FirstOrDefault();
    }

    [Fact]
    public void No_Auth_Block_Or_One_That_Requires_Nothing_Is_An_Open_Gate()
    {
        Assert.Null(MockAuthGate.FromConfiguration(null, null, null).Current);
        Assert.Null(MockAuthGate.FromConfiguration(MockConfiguration.Parse("""{ "auth": { "required": false } }"""), null, null).Current);
    }

    [Fact]
    public void An_Inline_Credential_Is_Required_As_Written()
    {
        var gate = MockAuthGate.FromConfiguration(
            MockConfiguration.Parse("""{ "auth": { "required": true, "scheme": "bearer", "credential": "s3cret" } }"""), null, null);

        Assert.Equal("s3cret", gate.Current!.Credential);
    }

    [Fact]
    public void A_Referenced_Auth_Recording_Is_Resolved_To_Its_Credential()
    {
        var gate = MockAuthGate.FromConfiguration(
            MockConfiguration.Parse("""{ "auth": { "required": true, "authRecordingId": "staging" } }"""), new Store(("staging", "tok")), null);

        Assert.Equal("tok", gate.Current!.Credential);
    }

    [Theory]
    [InlineData(true, "No auth recording 'staging'")]
    [InlineData(false, "no auth-recording store")]
    public void A_Reference_That_Does_Not_Resolve_Arms_No_Weaker_Gate(bool withStore, string reason)
    {
        var config = MockConfiguration.Parse("""{ "auth": { "required": true, "authRecordingId": "staging" } }""");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MockAuthGate.FromConfiguration(config, withStore ? new Store() : null, null));

        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }
}
