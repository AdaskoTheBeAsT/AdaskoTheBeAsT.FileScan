#pragma warning disable SCS0018, SEC0116 // Integration test fixture manages isolated temp rule directories under Path.GetTempPath().

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Engine.YaraX;
using AdaskoTheBeAsT.YaraX.Interop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.IntegrationTest;

public sealed class YaraXLiveFixture : IAsyncLifetime
{
    private ServiceProvider? _serviceProvider;
    private IHostedService[] _hostedServices = [];

    public string RulesDirectory { get; private set; } = string.Empty;

    public YaraXScanEngine Engine { get; private set; } = null!;

    public IYaraXScannerService ScannerService { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        RulesDirectory = Path.Combine(Path.GetTempPath(), "filescan-yarax-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(RulesDirectory);

        // Build EICAR rule using hex bytes so host AV does not quarantine the source code file.
        var eicarHex = Convert.ToHexString(ClamAvContainerFixture.EicarPayload);
        var rules = $$"""
                      rule Eicar_YaraX_Rule : eicar integration
                      {
                          meta:
                              severity = "high"
                              engine = "yarax"
                          strings:
                              $eicar = { {{eicarHex}} }
                          condition:
                              $eicar
                      }

                      rule YaraOnly_Marker_Rule : marker
                      {
                          meta:
                              severity = "medium"
                          strings:
                              $m = "ADASKO-FILESCAN-YARAX-ONLY-LIVE-MARKER-0002"
                          condition:
                              $m
                      }
                      """;

        await File.WriteAllTextAsync(Path.Combine(RulesDirectory, "integration.yar"), rules, Encoding.UTF8, ct);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFileScanYaraXEngine(
            configureYaraX: cfg =>
            {
                cfg.RulesDirectory = RulesDirectory;
                cfg.WorkerCount = 2;
                cfg.QueueCapacity = 16;
                cfg.MaxFileBytes = 10 * 1024 * 1024;
            });

        if (_serviceProvider is not null)
        {
            await _serviceProvider.DisposeAsync();
        }

        _serviceProvider = services.BuildServiceProvider();
        _hostedServices = [.. _serviceProvider.GetServices<IHostedService>()];
        foreach (var hosted in _hostedServices)
        {
            await hosted.StartAsync(ct);
        }

        ScannerService = _serviceProvider.GetRequiredService<IYaraXScannerService>();
        Engine = _serviceProvider.GetRequiredService<YaraXScanEngine>();
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _hostedServices.Length - 1; i >= 0; i--)
        {
            await _hostedServices[i].StopAsync(default);
        }

        if (_serviceProvider is not null)
        {
            await _serviceProvider.DisposeAsync();
        }

        if (!string.IsNullOrEmpty(RulesDirectory)
            && Directory.Exists(RulesDirectory))
        {
            Directory.Delete(RulesDirectory, recursive: true);
        }
    }
}
