namespace KeePassXC.CloudTransport;

// A real directory may be missing even when the account is authenticated. Object stores
// with virtual prefixes do not implement this optional internal diagnostic contract.
internal interface ICloudRootProbe
{
    Task<bool> RootExistsAsync(CancellationToken ct);
}
