using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using AdaskoTheBeAsT.Messaging.Abstractions;
using Microsoft.Extensions.Options;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class VerdictSinkResolver : IVerdictSinkResolver
{
    private readonly Dictionary<string, IVerdictSink> _sinks;
    private readonly string? _defaultSinkName;

    public VerdictSinkResolver(
        IEnumerable<IVerdictSink> sinks,
        IOptions<WorkerPipelineOptions>? options = null,
        IEnumerable<IMessagePublisher>? messagePublishers = null)
    {
        ArgumentNullException.ThrowIfNull(sinks);

        _sinks = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var sink in sinks)
        {
            ArgumentNullException.ThrowIfNull(sink);
            if (string.IsNullOrWhiteSpace(sink.SinkName))
            {
                throw new ArgumentException("Verdict sink SinkName cannot be null or whitespace.", nameof(sinks));
            }

            var normalizedName = sink.SinkName.Trim();
            if (!_sinks.TryAdd(normalizedName, sink))
            {
                throw new InvalidOperationException(
                    $"Duplicate FileScan verdict sink registration for SinkName '{normalizedName}'.");
            }
        }

        if (messagePublishers is not null)
        {
            foreach (var publisher in messagePublishers)
            {
                ArgumentNullException.ThrowIfNull(publisher);
                if (string.IsNullOrWhiteSpace(publisher.PublisherName))
                {
                    throw new ArgumentException(
                        "Message publisher PublisherName cannot be null or whitespace.",
                        nameof(messagePublishers));
                }

                var normalizedName = publisher.PublisherName.Trim();
                if (!_sinks.ContainsKey(normalizedName))
                {
                    _sinks.Add(normalizedName, new MessagingVerdictSink(publisher));
                }
            }
        }

        var configuredDefault = options?.Value.DefaultVerdictSinkName;
        _defaultSinkName = string.IsNullOrWhiteSpace(configuredDefault)
            ? null
            : configuredDefault.Trim();
    }

    public IReadOnlyCollection<string> SinkNames => _sinks.Keys;

    public bool TryGetSink(
        string? sinkName,
        [NotNullWhen(true)] out IVerdictSink? sink)
    {
        if (!string.IsNullOrWhiteSpace(sinkName))
        {
            return _sinks.TryGetValue(sinkName.Trim(), out sink);
        }

        if (_defaultSinkName is not null)
        {
            return _sinks.TryGetValue(_defaultSinkName, out sink);
        }

        if (_sinks.Count == 1)
        {
            sink = _sinks.Values.First();
            return true;
        }

        sink = null;
        return false;
    }

    public IVerdictSink GetRequiredSink(string? sinkName = null)
    {
        if (TryGetSink(sinkName, out var sink))
        {
            return sink;
        }

        var missingName = !string.IsNullOrWhiteSpace(sinkName)
            ? sinkName.Trim()
            : _defaultSinkName ?? "(default)";
        throw new FileScanVerdictSinkNotFoundException(missingName);
    }
}
