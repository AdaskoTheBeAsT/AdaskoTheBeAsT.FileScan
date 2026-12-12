using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Contracts;

/// <summary>
/// Machine-readable failure or incomplete reason code for scan jobs and engine evaluations.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScanFailureCode>))]
public enum ScanFailureCode
{
    None = 0,
    InvalidJob = 1,
    StoreNotFound = 2,
    InvalidObjectKey = 3,
    PayloadNotFound = 4,
    VersionMismatch = 5,
    LengthMismatch = 6,
    PayloadTooLarge = 7,
    ScanTimeout = 8,
    InvalidScanOptions = 9,
    ScanError = 10,
    ReplySinkNotFound = 11,
    HeuristicsLimitsExceeded = 12,
    EncryptedContent = 13,
    EngineUnavailable = 14,
    EngineNotConfigured = 15,
    ProtocolError = 16,
    AuthenticationFailed = 17,
}
