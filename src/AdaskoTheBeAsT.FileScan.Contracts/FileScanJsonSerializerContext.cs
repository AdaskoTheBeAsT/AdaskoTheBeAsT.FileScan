using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Source-generated System.Text.Json serializer context for Native AOT and trimming compatibility.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ScanVerdict))]
[JsonSerializable(typeof(ScanFailureCode))]
[JsonSerializable(typeof(ScanFinding))]
[JsonSerializable(typeof(ScanEngineOptions))]
[JsonSerializable(typeof(ScanEngineHealth))]
[JsonSerializable(typeof(ScanEngineResult))]
[JsonSerializable(typeof(ScanJob))]
[JsonSerializable(typeof(ScanJobResult))]
[JsonSerializable(typeof(ScanBytesRequest))]
[JsonSerializable(typeof(ScanReferenceRequest))]
[JsonSerializable(typeof(ScanResponse))]
[JsonSerializable(typeof(ReferenceScanResult))]
[JsonSerializable(typeof(EnginesStatusResponse))]
[JsonSerializable(typeof(IReadOnlyList<ScanFinding>))]
[JsonSerializable(typeof(IReadOnlyList<ScanEngineResult>))]
[JsonSerializable(typeof(IReadOnlyList<ScanEngineHealth>))]
public sealed partial class FileScanJsonSerializerContext : JsonSerializerContext;
