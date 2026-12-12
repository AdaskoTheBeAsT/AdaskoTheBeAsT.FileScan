using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public interface IPayloadStoreResolver
{
    IReadOnlyCollection<string> StoreNames { get; }

    bool TryGetStore(
        string storeName,
        [NotNullWhen(true)] out IPayloadStore? store);

    IPayloadStore GetRequiredStore(string storeName);
}
