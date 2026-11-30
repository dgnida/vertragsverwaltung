namespace Vertragsverwaltung;

/// <summary>Allgemeine Informationen zur Anwendung (Hersteller, Copyright, Version).</summary>
public static class AppInfo
{
    public const string ProductName = "Vertragsverwaltung";
    public const string Manufacturer = "Quick-Assets UG";
    public const string Version = "0.0.1";

    public static string Copyright => $"© {DateTime.Now.Year} {Manufacturer}";
}
