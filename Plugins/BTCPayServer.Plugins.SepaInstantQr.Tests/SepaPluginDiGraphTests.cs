#nullable enable
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.SepaInstantQr.Controllers;
using BTCPayServer.Plugins.SepaInstantQr.PaymentHandler;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Nop;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

/// <summary>
/// Regression guard against startup DI cycles / deadlocks when BTCPay resolves
/// IStartupTask (PluginMigrationRunner) -> PaymentMethodHandlerDictionary ->
/// SepaPaymentMethodHandler alongside confirmation sources and SepaPaymentRecorder.
/// </summary>
public class SepaPluginDiGraphTests
{
    [Fact]
    public async Task PluginServiceGraph_ResolvesAllStartupAndRuntimeServicesWithoutDeadlock()
    {
        var services = new ServiceCollection();

        // Minimal BTCPay host services required by SepaInstantQrPlugin registrations
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton(Options.Create(new DatabaseOptions
        {
            ConnectionString = "Host=127.0.0.1;Database=unused;Username=unused;Password=unused",
        }));
        services.AddSingleton(sp => new PaymentMethodHandlerDictionary(sp.GetServices<IPaymentMethodHandler>()));
        services.AddSingleton<PaymentService>(_ => null!);
        services.AddSingleton<InvoiceRepository>(_ => null!);
        services.AddSingleton<StoreRepository>(_ => null!);
        services.AddSingleton<EventAggregator>(_ => null!);
        services.AddTransient<SepaWebhookController>();

        var plugin = new SepaInstantQrPlugin();
        plugin.Execute(services);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });

        // Resolve on a background task with a hard timeout so any future DI
        // deadlock fails the test immediately instead of hanging CI.
        var resolutionTask = Task.Run(() =>
        {
            var startupTasks = provider.GetServices<IStartupTask>().ToList();
            Assert.Contains(startupTasks, t => t is PluginMigrationRunner);

            var handlers = provider.GetRequiredService<PaymentMethodHandlerDictionary>();
            Assert.True(handlers.Support(SepaInstantQrPlugin.SepaPaymentMethodId));

            var confirmationSources = provider.GetServices<IPaymentConfirmationSource>().ToList();
            Assert.Contains(confirmationSources, s => s.Id == "manual");
            Assert.Contains(confirmationSources, s => s.Id == "fio");
            Assert.Contains(confirmationSources, s => s.Id == "revolut");
            Assert.Contains(confirmationSources, s => s.Id == "wise");
            Assert.Contains(confirmationSources, s => s.Id == "nop-mqtt");
            Assert.Contains(confirmationSources, s => s.Id == "nop-rest");

            var pollingSources = provider.GetServices<IPollingConfirmationSource>().ToList();
            Assert.Contains(pollingSources, s => s.Id == "fio");
            Assert.Contains(pollingSources, s => s.Id == "revolut");
            Assert.Contains(pollingSources, s => s.Id == "wise");
            Assert.Contains(pollingSources, s => s.Id == "nop-rest");

            var webhookSources = provider.GetServices<IWebhookConfirmationSource>().ToList();
            Assert.Contains(webhookSources, s => s.Id == "revolut");
            Assert.Contains(webhookSources, s => s.Id == "wise");

            var hostedServices = provider.GetServices<IHostedService>().ToList();
            Assert.Contains(hostedServices, h => h is SepaPollingHostedService);
            Assert.Contains(hostedServices, h => h is NopMqttListener);

            using var scope = provider.CreateScope();
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<SepaWebhookController>());
        });

        var completed = await Task.WhenAny(resolutionTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(resolutionTask, completed);
        await resolutionTask;
    }
}
