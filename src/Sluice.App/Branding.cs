namespace Sluice.App;

/// <summary>
/// Every user-visible name in one place, so a rebrand is a single-file change and nothing
/// of the app that was studied during recon can leak into the product by accident.
/// </summary>
public static class Branding
{
    public const string Name = "Sluice";
    public const string Tagline = "Downloads, in parallel.";
    public const string Company = "Eden Kabamba";
    public const string Version = "0.1.0";

    public static string WindowTitle => Name;
    public static string AboutLine => $"{Name} {Version} — {Tagline}";
}
