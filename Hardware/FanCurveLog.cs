namespace AorusMonitor.Hardware;

/// <summary>
/// Curvas medidas de los modos de la BIOS (Normal, Silencioso y Gaming). La interfaz WMI no deja
/// leer las tablas del EC, así que se guardan las RPM reales en cada grado de temperatura
/// (media móvil por grado) mientras el modo está activo.
/// </summary>
public sealed class FanCurveLog
{
    public const int TMin = 30, TMax = 100;
    private const int Bins = TMax - TMin + 1;
    private const double Alpha = 0.15;

    private readonly Dictionary<FanMode, int[]> _bins = new();
    private readonly object _lock = new();

    public static bool IsBiosMode(FanMode m) => m is FanMode.Normal or FanMode.Silencioso or FanMode.Gaming;

    public FanCurveLog(Dictionary<string, int[]>? saved)
    {
        if (saved == null) return;
        foreach (var (key, values) in saved)
            if (Enum.TryParse<FanMode>(key, out var mode) && IsBiosMode(mode) && values?.Length == Bins)
                _bins[mode] = (int[])values.Clone();
    }

    public void Record(FanMode mode, float temp, int rpm)
    {
        if (!IsBiosMode(mode) || rpm is < 0 or > 20000) return;
        int t = (int)Math.Round(temp);
        if (t is < TMin or > TMax) return;
        lock (_lock)
        {
            if (!_bins.TryGetValue(mode, out var bins))
                _bins[mode] = bins = Enumerable.Repeat(-1, Bins).ToArray();
            int i = t - TMin;
            bins[i] = bins[i] < 0 ? rpm : (int)Math.Round(bins[i] + Alpha * (rpm - bins[i]));
        }
    }

    /// <summary>Grados con lectura, ordenados por temperatura.</summary>
    public IReadOnlyList<(int Temp, int Rpm)> Points(FanMode mode)
    {
        lock (_lock)
        {
            if (!_bins.TryGetValue(mode, out var bins)) return Array.Empty<(int, int)>();
            var list = new List<(int, int)>();
            for (int i = 0; i < Bins; i++)
                if (bins[i] >= 0) list.Add((TMin + i, bins[i]));
            return list;
        }
    }

    public void Clear(FanMode mode)
    {
        lock (_lock) _bins.Remove(mode);
    }

    public Dictionary<string, int[]> Export()
    {
        lock (_lock)
            return _bins.ToDictionary(kv => kv.Key.ToString(), kv => (int[])kv.Value.Clone());
    }
}
