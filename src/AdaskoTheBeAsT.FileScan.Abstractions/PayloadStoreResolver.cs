using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

public sealed class PayloadStoreResolver : IPayloadStoreResolver
{
    private readonly Dictionary<string, IPayloadStore> _stores;

    public PayloadStoreResolver(
        IEnumerable<IPayloadStore> stores,
        IEnumerable<IReadStorage>? readStorages = null)
    {
        ArgumentNullException.ThrowIfNull(stores);

        _stores = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var store in stores)
        {
            ArgumentNullException.ThrowIfNull(store);
            if (string.IsNullOrWhiteSpace(store.StoreName))
            {
                throw new ArgumentException("Payload store StoreName cannot be null or whitespace.", nameof(stores));
            }

            var normalizedName = store.StoreName.Trim();
            if (!_stores.TryAdd(normalizedName, store))
            {
                throw new InvalidOperationException(
                    $"Duplicate FileScan payload store registration for StoreName '{normalizedName}'.");
            }
        }

        if (readStorages is not null)
        {
            foreach (var storage in readStorages)
            {
                ArgumentNullException.ThrowIfNull(storage);
                if (string.IsNullOrWhiteSpace(storage.StoreName))
                {
                    throw new ArgumentException(
                        "Storage StoreName cannot be null or whitespace.",
                        nameof(readStorages));
                }

                var normalizedName = storage.StoreName.Trim();
                if (!_stores.ContainsKey(normalizedName))
                {
                    _stores.Add(normalizedName, new StoragePayloadStoreAdapter(storage));
                }
            }
        }
    }

    public IReadOnlyCollection<string> StoreNames => _stores.Keys;

    public bool TryGetStore(
        string storeName,
        [NotNullWhen(true)] out IPayloadStore? store)
    {
        if (string.IsNullOrWhiteSpace(storeName))
        {
            store = null;
            return false;
        }

        return _stores.TryGetValue(storeName.Trim(), out store);
    }

    public IPayloadStore GetRequiredStore(string storeName)
    {
        if (!TryGetStore(storeName, out var store))
        {
            throw new FileScanStoreNotFoundException(storeName ?? string.Empty);
        }

        return store;
    }
}
