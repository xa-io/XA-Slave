namespace XASlave.Windows;

public partial class SlaveWindow
{
    private bool TryRequireXagmanOnhTradeVersions(out string failure)
        => TryRequireXagmanOnhProviderIdentity(out failure) && TryGetXagmanTradeVersions(out _, out _, out failure);

    private bool TryRequireXagmanOnhProviderIdentity(out string failure)
    {
        failure = "The ONH Dropbox provider is unavailable or has changed.";
        if (onhCollectionHeld) return false;
        if (onhAdmissionProvider != null
            && plugin.DropboxQueue.IsXagmanProviderIdentityCurrent(onhAdmissionProvider, out failure)) return true;
        // Equal versions do not authorize mutating a replacement provider instance.
        HoldXagmanOnhCollection(failure);
        return false;
    }

}
