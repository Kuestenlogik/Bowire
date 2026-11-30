// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Sockets;
using Kuestenlogik.Bowire.Mock.Management;
using Kuestenlogik.Bowire.Mocking;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>
/// #1104 — a manager's mock gets the port it bound, so managers starting
/// mocks at the same moment never pick the same one, and a port another
/// process holds is passed over.
/// </summary>
public sealed class MockHostPortTests
{
    private static MockConfiguration Crud() => MockConfiguration.Parse("""
        { "buckets": [ { "name": "u", "data": [] } ], "crudRoutes": [ { "path": "/u", "bucket": "u" } ] }
        """);

    [Fact]
    public async Task Managers_Starting_At_Once_Each_Get_A_Port_Of_Their_Own()
    {
        await using var a = new BowireMockHostManager();
        await using var b = new BowireMockHostManager();
        var ct = TestContext.Current.CancellationToken;

        var starts = Enumerable.Range(0, 3)
            .SelectMany(i => new[] { a.StartFromConfigAsync(Crud(), "a" + i, 0, ct), b.StartFromConfigAsync(Crud(), "b" + i, 0, ct) })
            .ToArray();
        var handles = await Task.WhenAll(starts);

        Assert.Equal(handles.Length, handles.Select(h => h.Port).Distinct().Count());
        using var http = new HttpClient();
        foreach (var h in handles)
        {
            using var response = await http.GetAsync(new Uri(h.Url + "/u"), ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task A_Requested_Port_That_Is_Taken_Fails_The_Start_Rather_Than_Moving()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var taken = ((IPEndPoint)holder.LocalEndpoint).Port;
        await using var manager = new BowireMockHostManager();

        await Assert.ThrowsAnyAsync<IOException>(() =>
            manager.StartFromConfigAsync(Crud(), "pinned", taken, TestContext.Current.CancellationToken));
        Assert.Empty(manager.List());
    }
}
