#if MUESLI_STORE
using Muesli.Windows.Core.Services;

namespace Muesli.Windows.WinUI.Services;

// The test project links the capture contexts without loading WinUI or a Store account.
internal static class StoreUpdates
{
    internal static readonly StoreUpdatePolicy Policy = new(
        () => false, () => throw new InvalidOperationException("No Store in the test host."));
}
#endif
