// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Interceptor.Tests;

/// <summary>
/// #358 — the parts of the interceptor package that had no test of their
/// own: the activation flag the status endpoint reads, the start-up wiring
/// of <c>UseBowireInterceptor()</c>, and the log sanitiser every request
/// value passes through before it reaches a logger.
/// </summary>
public sealed class InterceptorWiringTests
{
    [Fact]
    public void Activation_StartsOff_AndStaysOnOnceMarked()
    {
        var activation = new InterceptorActivation();
        Assert.False(activation.Activated);

        activation.MarkActivated();
        activation.MarkActivated();

        Assert.True(activation.Activated);
    }

    [Fact]
    public void AddCore_RegistersTheStoresAsSingletons_AndIsIdempotent()
    {
        var services = new ServiceCollection();
        services.AddBowireInterceptorCore();
        services.AddBowireInterceptorCore();

        Assert.Single(services, d => d.ServiceType == typeof(InterceptedFlowStore));
        Assert.Single(services, d => d.ServiceType == typeof(InterceptorMockStore));

        using var provider = services.BuildServiceProvider();
        Assert.Same(provider.GetRequiredService<InterceptedFlowStore>(), provider.GetRequiredService<InterceptedFlowStore>());
        Assert.NotNull(provider.GetRequiredService<IOptions<BowireInterceptorOptions>>().Value);
    }

    [Fact]
    public void Use_WithoutTheStore_FailsWithAHintAtTheRegistration()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var app = new ApplicationBuilder(provider);

        var ex = Assert.Throws<InvalidOperationException>(() => app.UseBowireInterceptor());

        Assert.Contains("AddBowireInterceptorCore", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Use_MarksTheActivation_AndAppliesTheConfiguration()
    {
        var services = new ServiceCollection();
        services.AddBowireInterceptorCore();
        services.AddSingleton<InterceptorActivation>();
        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);

        var returned = app.UseBowireInterceptor(o => o.MaxBodyBytes = 4096);

        Assert.Same(app, returned);
        Assert.True(provider.GetRequiredService<InterceptorActivation>().Activated);
        Assert.Equal(4096, provider.GetRequiredService<IOptions<BowireInterceptorOptions>>().Value.MaxBodyBytes);
    }

    [Fact]
    public void Use_WithoutAnActivationFlag_StillMountsTheMiddleware()
    {
        var services = new ServiceCollection();
        services.AddBowireInterceptorCore();
        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);

        var returned = app.UseBowireInterceptor();

        Assert.Same(app, returned);
        Assert.NotNull(app.Build());
    }

    [Fact]
    public void Use_RejectsANullBuilder()
        => Assert.Throws<ArgumentNullException>(() => BowireInterceptorApplicationBuilderExtensions.UseBowireInterceptor(null!));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("/plain/path", "/plain/path")]
    [InlineData("/a\r\nInjected: yes", "/aInjected: yes")]
    [InlineData("\n\r\n", "")]
    [InlineData("GET\r", "GET")]
    public void LogSanitizer_StripsCarriageReturnsAndLineFeeds(string? value, string? expected)
        => Assert.Equal(expected, LogSanitizer.Strip(value));

    [Fact]
    public void LogSanitizer_ReturnsTheSameInstance_WhenThereIsNothingToStrip()
    {
        var value = "/no/line/breaks";
        Assert.Same(value, LogSanitizer.Strip(value));
    }
}
