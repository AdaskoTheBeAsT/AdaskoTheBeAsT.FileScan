using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.FileScan.Contracts;
using AdaskoTheBeAsT.FileScan.Grpc.Internal;
using AdaskoTheBeAsT.FileScan.Grpc.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Client.Grpc;

public sealed class FileScanGrpcScannerClient
    : IFileScanGrpcScannerClient,
        IDisposable
{
    private readonly IOptionsMonitor<FileScanGrpcClientOptions>? _optionsMonitor;
    private readonly FileScanGrpcClientOptions? _staticOptions;
    private readonly IFileScanGrpcAccessTokenProvider? _tokenProvider;
    private readonly GrpcChannel? _ownedChannel;
    private readonly FileScanScanner.FileScanScannerClient _client;
    private int _disposed;

    public FileScanGrpcScannerClient(
        IOptionsMonitor<FileScanGrpcClientOptions> optionsMonitor,
        IFileScanGrpcAccessTokenProvider? tokenProvider = null)
    {
        ArgumentNullException.ThrowIfNull(optionsMonitor);
        _optionsMonitor = optionsMonitor;
        _tokenProvider = tokenProvider;
        _ownedChannel = CreateChannel(optionsMonitor.CurrentValue);
        _client = new FileScanScanner.FileScanScannerClient(_ownedChannel);
    }

    public FileScanGrpcScannerClient(
        GrpcChannel channel,
        FileScanGrpcClientOptions? options = null,
        IFileScanGrpcAccessTokenProvider? tokenProvider = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _staticOptions = options ?? new FileScanGrpcClientOptions();
        _tokenProvider = tokenProvider;
        _client = new FileScanScanner.FileScanScannerClient(channel);
    }

    private FileScanGrpcClientOptions CurrentOptions =>
        _optionsMonitor?.CurrentValue ?? _staticOptions ?? new FileScanGrpcClientOptions();

    public async Task<Contracts.EnginesStatusResponse> GetEnginesStatusAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var reply = await ExecuteUnaryWithRetryAsync(
                async callOptions =>
                {
                    using var call = _client.GetEnginesStatusAsync(new GetEnginesStatusRequest(), callOptions);
                    return await call.ResponseAsync.ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);
        return FileScanGrpcContractMapper.FromProto(reply);
    }

    public async Task<Contracts.ScanResponse> ScanBytesAsync(
        ReadOnlyMemory<byte> data,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var request = new AdaskoTheBeAsT.FileScan.Grpc.V1.ScanBytesRequest
        {
            Data = ByteString.CopyFrom(data.Span),
            Options = FileScanGrpcContractMapper.ToProto(options),
        };

        var reply = await ExecuteUnaryWithRetryAsync(
                async callOptions =>
                {
                    using var call = _client.ScanBytesAsync(request, callOptions);
                    return await call.ResponseAsync.ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);
        return FileScanGrpcContractMapper.FromProto(reply);
    }

    public async Task<Contracts.ScanResponse> ScanStreamAsync(
        Stream source,
        long? expectedLength = null,
        ScanEngineOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(source);

        var effectiveExpectedLength = expectedLength;
        if (!effectiveExpectedLength.HasValue
            && source.CanSeek)
        {
            effectiveExpectedLength = Math.Max(0, source.Length - source.Position);
        }

        var callOptions = await CreateCallOptionsAsync(cancellationToken).ConfigureAwait(false);
        using var call = _client.ScanStream(callOptions);

        var header = new ScanStreamHeader
        {
            Options = FileScanGrpcContractMapper.ToProto(options),
        };
        if (effectiveExpectedLength.HasValue)
        {
            header.ExpectedLength = effectiveExpectedLength.Value;
        }

        await call.RequestStream
            .WriteAsync(
                new ScanStreamRequest
                {
                    Header = header,
                },
                cancellationToken)
            .ConfigureAwait(false);

        var chunkSize = Math.Clamp(CurrentOptions.ChunkSizeBytes, 4 * 1024, 1024 * 1024);
        await StreamPayloadChunksAsync(
                source,
                call.RequestStream,
                chunkSize,
                effectiveExpectedLength,
                cancellationToken)
            .ConfigureAwait(false);

        await call.RequestStream.CompleteAsync().ConfigureAwait(false);
        var reply = await call.ResponseAsync.ConfigureAwait(false);
        return FileScanGrpcContractMapper.FromProto(reply);
    }

    public async Task<ReferenceScanResult> ScanReferenceAsync(
        Contracts.ScanReferenceRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);

        var protoRequest = FileScanGrpcContractMapper.ToProto(request);
        var reply = await ExecuteUnaryWithRetryAsync(
                async callOptions =>
                {
                    using var call = _client.ScanReferenceAsync(protoRequest, callOptions);
                    return await call.ResponseAsync.ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);
        return FileScanGrpcContractMapper.FromProto(reply);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _ownedChannel?.Dispose();
        }
    }

    private static async Task StreamPayloadChunksAsync(
        Stream source,
        IClientStreamWriter<ScanStreamRequest> requestStream,
        int chunkSize,
        long? effectiveExpectedLength,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            long totalSent = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, chunkSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalSent += read;
                if (effectiveExpectedLength.HasValue
                    && totalSent > effectiveExpectedLength.Value)
                {
                    throw new InvalidDataException("Stream yielded more bytes than declared expectedLength.");
                }

                await requestStream
                    .WriteAsync(
                        new ScanStreamRequest
                        {
                            Chunk = ByteString.CopyFrom(buffer, 0, read),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (effectiveExpectedLength.HasValue
                && totalSent != effectiveExpectedLength.Value)
            {
                throw new InvalidDataException("Stream ended before yielding declared expectedLength bytes.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership transferred to GrpcChannel via DisposeHttpClient = true.")]
    [SuppressMessage(
        "Design",
        "CC0022:Should dispose object",
        Justification = "Ownership transferred to GrpcChannel via DisposeHttpClient = true.")]
    private static GrpcChannel CreateChannel(FileScanGrpcClientOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Address)
            || !Uri.TryCreate(options.Address.Trim(), UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("FileScanGrpcClient:Address must be a valid absolute HTTP/HTTPS URI.");
        }

        var handler = new SocketsHttpHandler
        {
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            KeepAlivePingDelay = TimeSpan.FromSeconds(60),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(30),
            EnableMultipleHttp2Connections = true,
        };

        return GrpcChannel.ForAddress(
            uri,
            new GrpcChannelOptions
            {
                HttpHandler = handler,
                DisposeHttpClient = true,
            });
    }

    private async Task<TResponse> ExecuteUnaryWithRetryAsync<TResponse>(
        Func<CallOptions, Task<TResponse>> callFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(callFactory);
        var opts = CurrentOptions;
        var maxAttempts = Math.Max(1, opts.MaxUnaryRetryAttempts);
        var delay = opts.InitialRetryBackoff > TimeSpan.Zero
            ? opts.InitialRetryBackoff
            : TimeSpan.FromMilliseconds(200);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var callOptions = await CreateCallOptionsAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await callFactory(callOptions).ConfigureAwait(false);
            }
            catch (RpcException ex) when (attempt < maxAttempts
                                          && ex.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
            }
        }

        throw new InvalidOperationException("gRPC unary call terminated unexpectedly without a result.");
    }

    private async Task<CallOptions> CreateCallOptionsAsync(CancellationToken cancellationToken)
    {
        var opts = CurrentOptions;
        var deadline = opts.Timeout > TimeSpan.Zero
            ? DateTime.UtcNow.Add(opts.Timeout)
            : (DateTime?)null;

        Metadata? headers = null;
        if (_tokenProvider is not null)
        {
            var token = await _tokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
            {
                headers = new Metadata
                {
                    {
                        "authorization", $"Bearer {token}"
                    },
                };
            }
        }

        return new CallOptions(headers: headers, deadline: deadline, cancellationToken: cancellationToken);
    }
}
