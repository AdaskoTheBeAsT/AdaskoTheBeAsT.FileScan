using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.FileScan.Engine.YaraX.Remote;

/// <summary>
/// Transport protocol used by <see cref="YaraXRemoteScanEngine"/> to communicate with a remote YARA-X WebApi host.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<YaraXRemoteTransport>))]
public enum YaraXRemoteTransport
{
    Http = 0,
    Grpc = 1,
}
