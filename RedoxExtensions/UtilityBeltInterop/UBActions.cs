using RedoxExtensions.Core.Utilities;

namespace RedoxExtensions.UtilityBeltInterop;

/// <summary>
/// Helper class for running UtilityBelt commands
/// </summary>
internal static class UBActions
{
    internal static void CreateFellow(string name)
    {
        ACUtilities.ProcessArbitraryCommand($"/ub fellow create {name}");
    }
}
