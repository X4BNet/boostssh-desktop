using System.Runtime.InteropServices;
using BoostSSH.Launching;
using Microsoft.CommandPalette.Extensions;

namespace BoostSSH.CommandPalette;

[Guid("683B7A19-142C-42AF-81B2-BA3726D1431E")]
public sealed partial class Extension(ManualResetEvent disposed) : IExtension, IDisposable
{
    private readonly ConnectionsProvider provider = new();
    public object? GetProvider(ProviderType type) => type == ProviderType.Commands ? provider : null;
    public void Dispose() { provider.Dispose(); disposed.Set(); }
}

[Guid("911EA305-5741-4C9B-BC74-608992C84866")]
public sealed partial class PackagedExtension(ManualResetEvent disposed) : IExtension, IDisposable
{
    private readonly ConnectionsProvider provider = new(SearchCatalogue.DirectoryPath,
        Windows.ApplicationModel.Package.Current.Id.FamilyName);
    public object? GetProvider(ProviderType type) => type == ProviderType.Commands ? provider : null;
    public void Dispose() { provider.Dispose(); disposed.Set(); }
}
