using System;

namespace AdaskoTheBeAsT.FileScan.Abstractions;

/// <summary>
/// Dependency injection registration entry describing a concrete leaf <see cref="IScanEngine"/>
/// so composite engines can compose multiple engines without circular <see cref="IScanEngine"/> resolution.
/// </summary>
public sealed record ScanEngineRegistration(
    string EngineName,
    Func<IServiceProvider, IScanEngine> ResolveEngine);
