// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.App.Cli;

/// <summary>
/// <c>bowire mock-data</c> — the data of a running <c>bowire mock</c> (#1100):
/// read, set and reset its buckets, switch its CRUD routes on and off, reload
/// the configuration's buckets and routes. A client of the mock's own control
/// surface (<c>/__bowire/mock/…</c>), so the mock has to run with
/// <c>--control-token</c>; the same operations the Mocks rail and the
/// <c>bowire.mock.data</c> MCP tool offer.
/// </summary>
internal static class MockDataCommand
{
    private const int ExitOk = 0;
    private const int ExitFailed = 1;
    private const int ExitUsage = 2;

    public static Command Build(IConfiguration cfg)
    {
        var cmd = new Command("mock-data", BowireLocale.T("cli.mock-data.command"));

        Option<string> Url() => new("--url")
        {
            Description = BowireLocale.T("cli.mock-data.url"),
            DefaultValueFactory = _ => cfg["Bowire:MockData:Url"]
                ?? "http://localhost:" + (cfg.GetValue<int?>("Bowire:Mock:Port") ?? 6000),
        };
        Option<string?> Token() => new("--control-token")
        {
            Description = BowireLocale.T("cli.mock-data.control-token"),
            DefaultValueFactory = _ => cfg["Bowire:Mock:ControlToken"],
        };
        Argument<string> Bucket() => new("bucket") { Description = BowireLocale.T("cli.mock-data.bucket") };
        Argument<string> RoutePath() => new("path") { Description = BowireLocale.T("cli.mock-data.path") };

        Command Leaf(string name, string description, Func<ParseResult, (HttpMethod Method, string SubPath, string? Body, string? Error)> request,
            params Symbol[] symbols)
        {
            var url = Url();
            var token = Token();
            var leaf = new Command(name, description);
            foreach (var s in symbols)
            {
                switch (s)
                {
                    case Argument a: leaf.Add(a); break;
                    case Option o: leaf.Add(o); break;
                }
            }
            leaf.Add(url);
            leaf.Add(token);
            leaf.SetAction(async (pr, ct) =>
            {
                var io = CommandIo.Resolve(pr.InvocationConfiguration.Output, pr.InvocationConfiguration.Error);
                var (method, subPath, body, error) = request(pr);
                if (error is not null)
                {
                    io.ErrLine("bowire mock-data " + name + ": " + error);
                    return ExitUsage;
                }
                using var http = new HttpClient();
                return await RunAsync(http, pr.GetValue(url)!, pr.GetValue(token), method, subPath, body, io, ct).ConfigureAwait(false);
            });
            return leaf;
        }

        cmd.Add(Leaf("buckets", BowireLocale.T("cli.mock-data.buckets.command"), _ => (HttpMethod.Get, "buckets", null, null)));

        var getBucket = Bucket();
        cmd.Add(Leaf("get", BowireLocale.T("cli.mock-data.get.command"),
            pr => (HttpMethod.Get, "buckets/" + Uri.EscapeDataString(pr.GetValue(getBucket)!), null, null), getBucket));

        var setBucket = Bucket();
        var file = new Option<string>("--file") { Description = BowireLocale.T("cli.mock-data.file"), Required = true };
        cmd.Add(Leaf("set", BowireLocale.T("cli.mock-data.set.command"), pr =>
        {
            var path = pr.GetValue(file)!;
            if (!File.Exists(path)) return (HttpMethod.Put, "", null, $"no file '{path}'.");
            return (HttpMethod.Put, "buckets/" + Uri.EscapeDataString(pr.GetValue(setBucket)!), File.ReadAllText(path), null);
        }, setBucket, file));

        var resetBucket = new Argument<string?>("bucket")
        {
            Description = BowireLocale.T("cli.mock-data.reset-bucket"),
            Arity = ArgumentArity.ZeroOrOne,
        };
        cmd.Add(Leaf("reset", BowireLocale.T("cli.mock-data.reset.command"), pr =>
        {
            var name = pr.GetValue(resetBucket);
            return (HttpMethod.Post, string.IsNullOrEmpty(name) ? "buckets/reset" : "buckets/" + Uri.EscapeDataString(name) + "/reset", null, null);
        }, resetBucket));

        cmd.Add(Leaf("routes", BowireLocale.T("cli.mock-data.routes.command"), _ => (HttpMethod.Get, "routes", null, null)));

        var enablePath = RoutePath();
        cmd.Add(Leaf("enable", BowireLocale.T("cli.mock-data.enable.command"),
            pr => (HttpMethod.Post, "routes/enabled", RouteBody(pr.GetValue(enablePath)!, enabled: true), null), enablePath));

        var disablePath = RoutePath();
        cmd.Add(Leaf("disable", BowireLocale.T("cli.mock-data.disable.command"),
            pr => (HttpMethod.Post, "routes/enabled", RouteBody(pr.GetValue(disablePath)!, enabled: false), null), disablePath));

        cmd.Add(Leaf("reload", BowireLocale.T("cli.mock-data.reload.command"), _ => (HttpMethod.Post, "reload", null, null)));
        return cmd;
    }

    private static string RouteBody(string path, bool enabled) =>
        new JsonObject { ["path"] = path, ["enabled"] = enabled }.ToJsonString();

    /// <summary>One request to the mock's control surface; prints the answer, exit 0 on success.</summary>
    internal static async Task<int> RunAsync(HttpClient http, string baseUrl, string? token, HttpMethod method, string subPath,
        string? body, CommandIo io, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token))
        {
            io.ErrLine("bowire mock-data: the mock's control token is required (--control-token, or Bowire:Mock:ControlToken). A mock serves its control surface only when started with --control-token.");
            return ExitUsage;
        }
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/__bowire/mock/" + subPath, UriKind.Absolute, out var target))
        {
            io.ErrLine($"bowire mock-data: '{baseUrl}' is not a URL.");
            return ExitUsage;
        }

        using var request = new HttpRequestMessage(method, target);
        request.Headers.Add("X-Bowire-Mock-Token", token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            io.ErrLine($"bowire mock-data: no mock answers at {baseUrl}: {ex.Message}");
            return ExitFailed;
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                io.OutLine(Pretty(text));
                return ExitOk;
            }
            var reason = response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "the control token does not match."
                : ErrorOf(text) ?? $"the mock answered {(int)response.StatusCode}.";
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound && string.IsNullOrWhiteSpace(text))
                reason = "the mock serves no control surface; start it with --control-token.";
            io.ErrLine("bowire mock-data: " + reason);
            return ExitFailed;
        }
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static string Pretty(string json)
    {
        try
        {
            return JsonNode.Parse(json)?.ToJsonString(Indented) ?? json;
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static string? ErrorOf(string json)
    {
        try
        {
            return JsonNode.Parse(json)?["error"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
