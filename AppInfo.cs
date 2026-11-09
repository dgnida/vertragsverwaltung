namespace QuickHelpDesk;

/// <summary>Allgemeine Informationen zur Anwendung (Hersteller, Copyright, Version).</summary>
public static class AppInfo
{
    public const string ProductName = "Quick HelpDesk";
    public const string Manufacturer = "Quick-Assets UG";
    public const string Version = "1.1.0";

    public static string Copyright => $"© {DateTime.Now.Year} {Manufacturer}";
}
