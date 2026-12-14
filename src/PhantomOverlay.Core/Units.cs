using System.Globalization;

namespace PhantomOverlay;

/// <summary>Unidades de exibição escolhidas pelo usuário. Os sensores sempre leem em °C; converta só ao mostrar.</summary>
public static class Units
{
    /// <summary>Mostrar temperaturas em Fahrenheit.</summary>
    public static bool Fahrenheit { get; set; }

    /// <summary>"°C" ou "°F".</summary>
    public static string TempUnit => Fahrenheit ? "°F" : "°C";

    /// <summary>Converte uma temperatura em °C para a unidade escolhida.</summary>
    public static double Temp(double celsius) => Fahrenheit ? celsius * 9 / 5 + 32 : celsius;

    /// <summary>Converte uma diferença de temperatura (ex.: "subiu 12 °C").</summary>
    public static double TempDelta(double celsius) => Fahrenheit ? celsius * 9 / 5 : celsius;

    /// <summary>Converte da unidade escolhida de volta para °C (campos onde o usuário digita um limite).</summary>
    public static double ToCelsius(double shown) => Fahrenheit ? (shown - 32) * 5 / 9 : shown;

    /// <summary>"52 °C" / "126 °F"; null ou NaN = "–". fmt é o formato do número.</summary>
    public static string FormatTemp(double? celsius, string fmt = "0", bool space = true)
        => celsius is double c && !double.IsNaN(c)
            ? Temp(c).ToString(fmt, CultureInfo.CurrentCulture) + (space ? " " : "") + TempUnit
            : "–";
}
