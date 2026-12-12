#pragma warning disable SCS0018, SEC0116 // Integration test fixture manages isolated temp directories under Path.GetTempPath().

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.ClamAV.Client;
using AdaskoTheBeAsT.FileScan.Engine.ClamAV;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace AdaskoTheBeAsT.FileScan.IntegrationTest;

public sealed class ClamAvContainerFixture : IAsyncLifetime
{
    public const string EnableEnvVar = "FILESCAN_RUN_CONTAINER_TESTS";
    public const string FallbackEnableEnvVar = "CLAMAV_RUN_CONTAINER_TESTS";
    public const string ClamOnlySignature = "Test.FileScan.ClamOnly";
    public const string EicarSignature = "Test.FileScan.Eicar";

    private const int ClamAvPort = 3310;

    private IContainer? _container;

    // Standard EICAR 68-byte test string encoded in Base64 so host AV scanners do not quarantine test sources.
    public static byte[] EicarPayload { get; } =
        Convert.FromBase64String(
            "WDVPIVAlQEFQWzRcUFpYNTQoUF4pN0NDKTd9JEVJQ0FSLVNUQU5EQVJELUFOVElWSVJVUy1URVNULUZJTEUhJEgrSCo=");

    public static byte[] ClamOnlyPayload { get; } =
        Encoding.UTF8.GetBytes("ADASKO-FILESCAN-CLAMAV-ONLY-LIVE-MARKER-0001");

    public static byte[] YaraOnlyPayload { get; } =
        Encoding.UTF8.GetBytes("ADASKO-FILESCAN-YARAX-ONLY-LIVE-MARKER-0002");

    public bool IsEnabled { get; private set; }

    public string SkipReason { get; private set; } = string.Empty;

    public string Host { get; private set; } = "127.0.0.1";

    public int Port { get; private set; }

    public string HostRootDirectory { get; private set; } = string.Empty;

    public string HostDatabaseDirectory { get; private set; } = string.Empty;

    [SuppressMessage(
        "Security",
        "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "ClamAV .hdb signature format specifically requires MD5 file hashes.")]
    [SuppressMessage(
        "Security",
        "SCS0006:Weak hashing function",
        Justification = "ClamAV .hdb signature format specifically requires MD5 file hashes.")]
    [SuppressMessage(
        "Security",
        "SEC0106:Weak Hash Algorithm",
        Justification = "ClamAV .hdb signature format specifically requires MD5 file hashes.")]
    public static string BuildHdbEntry(
        byte[] payload,
        string signatureName)
    {
        var hash = Convert.ToHexStringLower(MD5.HashData(payload));
        return string.Create(CultureInfo.InvariantCulture, $"{hash}:{payload.Length}:{signatureName}");
    }

    public static ClamAvScanEngine CreateEngine(ClamAvClient client) => new(client);

    public ClamAvClient CreateClient(long maximumFileBytes = 25L * 1024 * 1024) =>
        new(
            new ClamAvClientOptions
            {
                TransportMode = ClamAvTransportMode.Tcp,
                Host = Host,
                Port = Port,
                MaximumFileBytes = maximumFileBytes,
                IncludeVersionInResults = true,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                CommandTimeout = TimeSpan.FromSeconds(15),
                ScanTimeout = TimeSpan.FromSeconds(60),
            });

    public async ValueTask InitializeAsync()
    {
        var optIn = Environment.GetEnvironmentVariable(EnableEnvVar)
                    ?? Environment.GetEnvironmentVariable(FallbackEnableEnvVar);
        if (!string.Equals(optIn, "true", StringComparison.OrdinalIgnoreCase))
        {
            IsEnabled = false;
            SkipReason =
                $"Set {EnableEnvVar}=true (or {FallbackEnableEnvVar}=true) to run live ClamAV Testcontainers tests.";
            return;
        }

        HostRootDirectory = Path.Combine(Path.GetTempPath(), "filescan-clamav-integ-" + Guid.NewGuid().ToString("N"));
        HostDatabaseDirectory = Path.Combine(HostRootDirectory, "db");
        Directory.CreateDirectory(HostDatabaseDirectory);

        var ct = TestContext.Current.CancellationToken;
        var hdbContent = string.Join(
                             '\n',
                             BuildHdbEntry(EicarPayload, EicarSignature),
                             BuildHdbEntry(ClamOnlyPayload, ClamOnlySignature))
                         + "\n";
        await File.WriteAllTextAsync(Path.Combine(HostDatabaseDirectory, "custom.hdb"), hdbContent, Encoding.ASCII, ct);

        var image = Environment.GetEnvironmentVariable("CLAMAV_TEST_IMAGE");
        if (string.IsNullOrWhiteSpace(image))
        {
            image = "clamav/clamav:1.4";
        }

        // "--foreground" invokes clamd directly without freshclam network downloads (~2s cold start).
        _container = new ContainerBuilder(image)
            .WithCommand("--foreground")
            .WithEnvironment("CLAMD_CONF_StreamMaxLength", "10M")
            .WithPortBinding(ClamAvPort, assignRandomHostPort: true)
            .WithBindMount(HostDatabaseDirectory, "/var/lib/clamav", AccessMode.ReadWrite)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(ClamAvPort))
            .Build();

        await _container.StartAsync(ct);

        Host = _container.Hostname;
        Port = _container.GetMappedPublicPort(ClamAvPort);

        await WaitForClamdPingAsync();
        IsEnabled = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        if (!string.IsNullOrEmpty(HostRootDirectory)
            && Directory.Exists(HostRootDirectory))
        {
            Directory.Delete(HostRootDirectory, recursive: true);
        }
    }

    private async Task WaitForClamdPingAsync()
    {
        using var client = CreateClient();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!timeoutCts.IsCancellationRequested)
        {
            try
            {
                if (await client.PingAsync(timeoutCts.Token))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), timeoutCts.Token);
        }

        throw new TimeoutException("ClamAV container started but did not respond to zPING within 60 seconds.");
    }
}
