using Windows.Networking.Connectivity;

namespace Resurgence.Launcher;

/// <summary>Whether Windows calls the line metered; false when it does not say.</summary>
static class MeteredNetwork
{
    public static bool Now()
    {
        try
        {
            var cost = NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost();
            return cost is not null && (cost.NetworkCostType is NetworkCostType.Fixed or NetworkCostType.Variable || cost.Roaming || cost.OverDataLimit);
        }
        catch (Exception) { return false; }  // a system service that is off: not known
    }
}
