using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace WoD.Sdk.Beta.Be.Jobs.Core;

/// <summary>Tells the options monitor to rebuild one periodic job's options when the host configuration reloads.</summary>
/// <param name="name">The job's name.</param>
/// <param name="configuration">The host configuration; <see langword="null"/> when the host has none, so the options never change.</param>
internal sealed class PeriodicJobConfigurationChangeTokenSource(string name, IConfiguration? configuration) : IOptionsChangeTokenSource<PeriodicJobOptions>
{
    /// <inheritdoc />
    public string? Name { get; } = name;

    /// <inheritdoc />
    public IChangeToken GetChangeToken() => configuration?.GetReloadToken() ?? NullChangeToken.Singleton;
}
