// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using Grpc.Core;
using Kuestenlogik.Bowire.LearnedMethods;
using Kuestenlogik.Bowire.LearnedMethods.V1;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kuestenlogik.Bowire.App.Cli;

/// <summary>
/// <c>bowire forget &lt;protocol&gt; &lt;url&gt; &lt;service&gt; &lt;method&gt; --workspace &lt;id&gt;</c>
/// (#1154): forget a method a protocol plugin learned from traffic. Calls
/// <see cref="LearnedMethodsRpc"/>, the handler behind the LearnedMethods gRPC
/// service the workbench uses, so the CLI checks and fails alike. What is
/// learned lives in the workspace's <c>plugin-state.json</c>, so a running
/// workbench stops listing the method at once.
/// </summary>
internal static class ForgetCommand
{
    private const int ExitOk = 0;
    private const int ExitUsage = 64;
    private const int ExitDataErr = 65;
    private const int ExitNoInput = 66;

    public static Command Build()
    {
        var protocolArg = new Argument<string>("protocol") { Description = BowireLocale.T("cli.forget.protocol") };
        var urlArg = new Argument<string>("url") { Description = BowireLocale.T("cli.forget.url") };
        var serviceArg = new Argument<string>("service") { Description = BowireLocale.T("cli.forget.service") };
        var methodArg = new Argument<string>("method") { Description = BowireLocale.T("cli.forget.method") };
        var workspaceOpt = new Option<string?>("--workspace") { Description = BowireLocale.T("cli.forget.workspace") };
        var storageRootOpt = new Option<string?>("--storage-root") { Description = BowireLocale.T("cli.forget.storage-root") };

        var forget = new Command("forget", BowireLocale.T("cli.forget.command"));
        forget.Add(protocolArg);
        forget.Add(urlArg);
        forget.Add(serviceArg);
        forget.Add(methodArg);
        forget.Add(workspaceOpt);
        forget.Add(storageRootOpt);
        forget.SetAction((pr, ct) =>
        {
            var io = CommandIo.Resolve(pr.InvocationConfiguration.Output, pr.InvocationConfiguration.Error);
            var request = new ForgetLearnedMethodRequest
            {
                Protocol = pr.GetValue(protocolArg) ?? "",
                ServerUrl = pr.GetValue(urlArg) ?? "",
                Service = pr.GetValue(serviceArg) ?? "",
                Method = pr.GetValue(methodArg) ?? "",
                WorkspaceId = pr.GetValue(workspaceOpt) ?? "",
                StorageRoot = pr.GetValue(storageRootOpt) ?? "",
            };
            // Plugin assemblies are already in the AppDomain: Program.cs runs
            // the plugin loader before subcommand dispatch.
            return RunAsync(BowireProtocolRegistry.Discover().Protocols, request, io, ct);
        });
        return forget;
    }

    /// <summary>
    /// Forget <paramref name="request"/>'s method among <paramref name="protocols"/>.
    /// The plugins that learn methods are handed the workspace state store
    /// first, the one service they keep what they learned in.
    /// </summary>
    internal static async Task<int> RunAsync(
        IReadOnlyList<IBowireProtocol> protocols, ForgetLearnedMethodRequest request, CommandIo io, CancellationToken ct)
    {
        using (var services = new ServiceCollection()
                   .AddSingleton<IBowirePluginState, BowirePluginStateStore>()
                   .BuildServiceProvider())
        {
            foreach (var learning in protocols.Where(p => p is IBowireLearnedMethods)) learning.Initialize(services);

            try
            {
                await LearnedMethodsRpc.ForgetAsync(protocols, request, NullLogger.Instance, ct).ConfigureAwait(false);
            }
            catch (RpcException ex)
            {
                await io.Err.WriteLineAsync("bowire forget: " + ex.Status.Detail).ConfigureAwait(false);
                return ex.StatusCode switch
                {
                    StatusCode.InvalidArgument => ExitUsage,
                    StatusCode.NotFound => ExitNoInput,
                    _ => ExitDataErr,
                };
            }
        }

        await io.Out.WriteLineAsync(
            $"Forgot {request.Service}/{request.Method} ({request.Protocol}) on {request.ServerUrl} in workspace '{request.WorkspaceId}'.").ConfigureAwait(false);
        return ExitOk;
    }
}
