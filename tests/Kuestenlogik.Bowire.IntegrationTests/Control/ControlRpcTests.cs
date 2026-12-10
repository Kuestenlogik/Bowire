// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>
/// #1185: presets and the binding document through bowire.control.v1's JSON
/// transcoding, as the workbench reaches them.
/// </summary>
public sealed class ControlRpcTests : IAsyncLifetime
{
    private readonly PresetPlugin _plugin = new();
    private InvokeServiceTests.Host _host = null!;
    private string _root = null!;

    public async ValueTask InitializeAsync()
    {
        _ = typeof(BowireControlServiceContribution).Assembly;
        _root = Path.Combine(Path.GetTempPath(), $"control-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _host = await InvokeServiceTests.StartAsync(_plugin);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    internal static BowireControlBinding Axis(string id, int index) => new(
        id, "stick.x", "HidJoystick", "ReportAxis",
        $$$"""{"Axis":{"KeyAxisIndex":{{{index}}},"Value":0}}""", "Axis.Value",
        -1, 1, 0, DeadMan: true, "Axis.KeyAxisIndex");

    internal sealed class PresetPlugin : IBowireProtocol, IBowireControlPresets
    {
        public List<BowireControlPreset> Presets { get; } =
        [
            new("drone", "Drone", [Axis("roll", 0)], [new BowireControlElement("right", "stick_spring", "Right stick")]),
            new("gimbal", "Gimbal", [Axis("yaw", 4)], []),
        ];

        public string Id => "fake";
        public string Name => "fake";
        public string IconSvg => "<svg/>";
        public IReadOnlyList<BowireControlPreset> GetControlPresets() => [.. Presets];

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }

    private async Task<JsonElement> GetJson(string path)
    {
        using var response = await _host.Http.GetAsync(new Uri("/bowire" + path, UriKind.Relative), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<HttpResponseMessage> Save(string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _host.Http.PutAsync(new Uri("/bowire/api/v1/control/bindings", UriKind.Relative), content, TestContext.Current.CancellationToken);
    }

    private static readonly object[] RightStick = [new { id = "right", kind = "stick_spring", label = "Right stick" }];

    private string Document(long expected, string presetId = "drone", object[]? elements = null) => JsonSerializer.Serialize(new
    {
        workspaceId = "ws-1",
        storageRoot = _root,
        expectedRevision = expected.ToString(System.Globalization.CultureInfo.InvariantCulture),
        document = new
        {
            presetId,
            elements = elements ?? RightStick,
            bindings = new[]
            {
                new { id = "roll", input = "right.x", service = "HidJoystick", method = "ReportAxis",
                      template = """{"Axis":{"KeyAxisIndex":0,"Value":0}}""", valuePath = "Axis.Value",
                      min = -1.0, max = 1.0, neutral = 0.0, deadMan = true, targetKeyPath = "Axis.KeyAxisIndex" },
            },
        },
    });

    [Fact]
    public async Task GetPresets_ReturnsAFakePluginsPresets()
    {
        var page = await GetJson("/api/v1/control/presets");

        var presets = page.GetProperty("presets").EnumerateArray().ToList();
        Assert.Equal(["drone", "gimbal"], presets.Select(p => p.GetProperty("id").GetString()));
        Assert.All(presets, p => Assert.Equal("fake", p.GetProperty("pluginId").GetString()));
        var roll = Assert.Single(presets[0].GetProperty("bindings").EnumerateArray());
        Assert.Equal("Axis.Value", roll.GetProperty("valuePath").GetString());
        Assert.True(roll.GetProperty("deadMan").GetBoolean());
        var right = Assert.Single(presets[0].GetProperty("elements").EnumerateArray());
        Assert.Equal("stick_spring", right.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task GetPresets_PagesWithAStableCursor_AndAPresetAddedMeanwhileIsNotSeenTwice()
    {
        var first = await GetJson("/api/v1/control/presets?pageSize=1");
        Assert.Equal("drone", Assert.Single(first.GetProperty("presets").EnumerateArray()).GetProperty("id").GetString());
        var token = first.GetProperty("nextPageToken").GetString();
        Assert.False(string.IsNullOrEmpty(token));

        // Added before the cursor: an offset would now show "drone" again.
        _plugin.Presets.Insert(0, new BowireControlPreset("arm", "Arm", [Axis("lift", 8)], []));

        var second = await GetJson("/api/v1/control/presets?pageSize=1&pageToken=" + Uri.EscapeDataString(token!));
        Assert.Equal("gimbal", Assert.Single(second.GetProperty("presets").EnumerateArray()).GetProperty("id").GetString());
        var last = second.TryGetProperty("nextPageToken", out var next) ? next.GetString() : "";
        if (!string.IsNullOrEmpty(last))
        {
            var third = await GetJson("/api/v1/control/presets?pageSize=1&pageToken=" + Uri.EscapeDataString(last));
            Assert.Empty(third.TryGetProperty("presets", out var rest) ? rest.EnumerateArray().ToList() : []);
        }
    }

    [Fact]
    public async Task SaveBindings_ThenGet_RoundTrips()
    {
        using var saved = await Save(Document(0));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var doc = await GetJson($"/api/v1/control/bindings?workspaceId=ws-1&storageRoot={Uri.EscapeDataString(_root)}");
        Assert.Equal("drone", doc.GetProperty("presetId").GetString());
        Assert.Equal(1, doc.GetProperty("revision").GetInt64());
        var roll = Assert.Single(doc.GetProperty("bindings").EnumerateArray());
        Assert.Equal("""{"Axis":{"KeyAxisIndex":0,"Value":0}}""", roll.GetProperty("template").GetString());
    }

    [Fact]
    public async Task SaveBindings_KeepsTheElements()
    {
        using (var saved = await Save(Document(0, elements: [
            new { id = "left", kind = "stick_spring", label = "Lift and yaw" },
            new { id = "zoom", kind = "stepper", label = "Zoom", orientation = "vertical" },
            new { id = "lift", kind = "lever", label = "Lift", orientation = "vertical", centered = true, springs = true },
        ]))) Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var doc = await GetJson($"/api/v1/control/bindings?workspaceId=ws-1&storageRoot={Uri.EscapeDataString(_root)}");
        var elements = doc.GetProperty("elements").EnumerateArray().ToList();
        Assert.Equal(["left", "zoom", "lift"], elements.Select(e => e.GetProperty("id").GetString()));
        Assert.Equal("vertical", elements[1].GetProperty("orientation").GetString());
        Assert.True(elements[2].GetProperty("centered").GetBoolean());
        Assert.True(elements[2].GetProperty("springs").GetBoolean());
    }

    [Theory]
    [InlineData("knob", "right")]
    [InlineData("stick_spring", "")]
    [InlineData("stick_spring", "two words")]
    public async Task SaveBindings_WithAnElementThatIsNotValid_IsRefused(string kind, string id)
    {
        using var refused = await Save(Document(0, elements: [new { id, kind, label = "x" }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var doc = await GetJson($"/api/v1/control/bindings?workspaceId=ws-1&storageRoot={Uri.EscapeDataString(_root)}");
        Assert.Equal(0, doc.GetProperty("revision").GetInt64());
    }

    [Fact]
    public async Task SaveBindings_WithTwoElementsOfOneName_IsRefused()
    {
        using var refused = await Save(Document(0, elements: [
            new { id = "left", kind = "stick_spring", label = "a" },
            new { id = "left", kind = "lever", label = "b" },
        ]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("left", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveBindings_WithAStaleRevision_IsRefused()
    {
        using (var first = await Save(Document(0))) Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var stale = await Save(Document(0, "gimbal"));

        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Contains("REVISION_CONFLICT", await stale.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        var doc = await GetJson($"/api/v1/control/bindings?workspaceId=ws-1&storageRoot={Uri.EscapeDataString(_root)}");
        Assert.Equal("drone", doc.GetProperty("presetId").GetString());
    }

    [Fact]
    public async Task Bindings_AreStoredInTheTestsOwnRoot()
    {
        using (var saved = await Save(Document(0))) Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        Assert.True(File.Exists(Path.Combine(_root, "control", "bindings.json")));
    }

    [Fact]
    public async Task GetBindings_WhenNoneAreSaved_IsAnEmptyDocumentAtRevisionZero()
    {
        var doc = await GetJson($"/api/v1/control/bindings?workspaceId=ws-1&storageRoot={Uri.EscapeDataString(_root)}");

        Assert.False(doc.TryGetProperty("bindings", out var list) && list.GetArrayLength() > 0);
        Assert.False(doc.TryGetProperty("revision", out var revision) && revision.GetInt64() != 0);
    }
}
