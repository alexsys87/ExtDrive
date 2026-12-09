namespace ExtDrive.App.Localization;

/// <summary>Turns values into localized display text.</summary>
public static class Formatting
{
    private static readonly string[] Units = ["Unit_B", "Unit_KB", "Unit_MB", "Unit_GB", "Unit_TB"];

    public static string Size(long? bytes)
    {
        if (bytes is not { } value)
        {
            return "—";
        }

        double size = value;
        var unit = 0;
        while (size >= 1024 && unit < Units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        var format = unit == 0 ? "0" : size < 10 ? "0.##" : size < 100 ? "0.#" : "0";
        return $"{size.ToString(format, Loc.Instance.Culture)} {Loc.Get(Units[unit])}";
    }
}
