namespace Medallion.Threading.Tests;

internal static class TargetFramework
{
    public const string Current =
#if NET472
            "net472";
#elif NET10_0
            "net10.0";
#endif
}
