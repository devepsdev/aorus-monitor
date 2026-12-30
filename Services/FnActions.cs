using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.Devices.Radios;

namespace AorusMonitor.Services;

/// <summary>Acciones de las teclas Fn: brillo, Wi‑Fi, apagar pantalla y touchpad.</summary>
public static class FnActions
{
    // ------------------------------------------------------------------ brillo

    public static int? GetBrightness()
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active=TRUE");
            foreach (var o in s.Get()) return Convert.ToInt32(o["CurrentBrightness"]);
        }
        catch { }
        return null;
    }

    /// <summary>Cambia el brillo de la pantalla interna en pasos de 10 % y devuelve el nuevo valor.</summary>
    public static int? StepBrightness(int delta)
    {
        int? current = GetBrightness();
        if (current is null) return null;
        int target = Math.Clamp((int)Math.Round((current.Value + delta) / 10.0) * 10, 0, 100);
        try
        {
            using var cls = new ManagementClass(@"root\wmi", "WmiMonitorBrightnessMethods", null);
            foreach (ManagementObject o in cls.GetInstances())
            {
                o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)target });
                return target;
            }
        }
        catch { }
        return null;
    }

    // ------------------------------------------------------------------ Wi‑Fi

    /// <summary>Enciende o apaga la radio Wi‑Fi (igual que el ajuste rápido de Windows). Devuelve el nuevo estado.</summary>
    public static async Task<bool?> ToggleWifiAsync()
    {
        try
        {
            await Radio.RequestAccessAsync();
            var radios = await Radio.GetRadiosAsync();
            var wifi = radios.FirstOrDefault(r => r.Kind == RadioKind.WiFi);
            if (wifi is null) return null;
            var target = wifi.State == RadioState.On ? RadioState.Off : RadioState.On;
            var result = await wifi.SetStateAsync(target);
            return result == RadioAccessStatus.Allowed ? target == RadioState.On : null;
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ pantalla

    /// <summary>
    /// Apaga la pantalla; se vuelve a encender al tocar una tecla o el ratón.
    /// La orden va a una única ventana propia: mandarla a todas (HWND_BROADCAST) hace que
    /// la pantalla se apague y encienda sola de forma errática.
    /// </summary>
    public static async Task ScreenOffAsync(IntPtr ownWindow)
    {
        await Task.Delay(700); // que al soltar la tecla no se vuelva a encender
        PostMessage(ownWindow, 0x0112 /* WM_SYSCOMMAND */, new IntPtr(0xF170 /* SC_MONITORPOWER */), new IntPtr(2));
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    // ------------------------------------------------------------------ touchpad

    // El chip del touchpad aparece en Windows como varios dispositivos HID: el panel táctil y un
    // «ratón» básico. Cada vez que recupera la corriente (suspensión, apagado) arranca en modo ratón,
    // y si el panel está deshabilitado Windows no lo saca de ahí: con solo el panel deshabilitado, el
    // touchpad volvía a funcionar. Por eso se deshabilitan los dos; Windows recuerda ese estado.

    private const string TouchpadHardwareId = "HID_DEVICE_UP:000D_U:0005";
    private const string MouseHardwareId = "HID_DEVICE_UP:0001_U:0002";

    private sealed record TouchpadPart(string Id, bool IsPanel, bool Enabled);

    private static readonly SemaphoreSlim TouchpadLock = new(1, 1);

    /// <summary>Panel táctil y ratón básico del mismo chip. Vacío si no hay touchpad.</summary>
    private static List<TouchpadPart> FindTouchpad()
    {
        var parts = new List<TouchpadPart>();
        try
        {
            using var s = new ManagementObjectSearcher(
                "SELECT PNPDeviceID, HardwareID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPClass='HIDClass' OR PNPClass='Mouse'");
            foreach (var o in s.Get())
            {
                var hardware = o["HardwareID"] as string[] ?? [];
                bool isPanel = hardware.Contains(TouchpadHardwareId, StringComparer.OrdinalIgnoreCase);
                if (!isPanel && !hardware.Contains(MouseHardwareId, StringComparer.OrdinalIgnoreCase)) continue;
                // ConfigManagerErrorCode 22 = deshabilitado
                parts.Add(new(o["PNPDeviceID"]!.ToString()!, isPanel, Convert.ToInt32(o["ConfigManagerErrorCode"]) != 22));
            }
        }
        catch
        {
            return [];
        }

        // Los demás ratones (USB, Bluetooth…) no se tocan: solo cuenta el que comparte chip con el panel.
        if (parts.Find(p => p.IsPanel) is not { } panel) return [];
        string chip = ChipOf(panel.Id);
        return parts.FindAll(p => ChipOf(p.Id).Equals(chip, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>«HID\CUST0001&amp;COL03\5&amp;36709956&amp;0&amp;0002» → «HID\CUST0001\5&amp;36709956&amp;0»: sin el número de colección.</summary>
    private static string ChipOf(string id)
    {
        id = Regex.Replace(id, @"&COL[0-9A-F]+(?=\\)", "", RegexOptions.IgnoreCase);
        int last = id.LastIndexOf('&');
        return last > 0 ? id[..last] : id;
    }

    /// <summary>Activa o desactiva el touchpad. Devuelve el nuevo estado (true = activo) o null si no se pudo.</summary>
    public static Task<bool?> ToggleTouchpadAsync() => Task.Run(async () =>
    {
        await TouchpadLock.WaitAsync();
        try
        {
            var parts = FindTouchpad();
            if (parts.Count == 0) return null;
            // Con una sola parte activa el touchpad puede seguir moviendo el puntero: cuenta como activo.
            return await SetTouchpadAsync(parts, enable: !parts.Exists(p => p.Enabled));
        }
        finally { TouchpadLock.Release(); }
    });

    /// <summary>
    /// Si el panel quedó deshabilitado pero su ratón básico no (así lo dejaban las versiones hasta la 1.2.3),
    /// termina de desactivarlo. No hace nada si el touchpad está activo.
    /// </summary>
    public static Task CompleteTouchpadOffAsync() => Task.Run(async () =>
    {
        await TouchpadLock.WaitAsync();
        try
        {
            var parts = FindTouchpad();
            if (parts.Exists(p => p.IsPanel && !p.Enabled) && parts.Exists(p => p.Enabled))
                await SetTouchpadAsync(parts, enable: false);
        }
        finally { TouchpadLock.Release(); }
    });

    private static async Task<bool?> SetTouchpadAsync(List<TouchpadPart> parts, bool enable)
    {
        try
        {
            foreach (var part in parts.Where(p => p.Enabled != enable))
            {
                using var p = Process.Start(new ProcessStartInfo("pnputil.exe",
                    $"{(enable ? "/enable-device" : "/disable-device")} \"{part.Id}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                });
                if (p is null) return null;
                await p.StandardOutput.ReadToEndAsync();
                await p.WaitForExitAsync();
            }
        }
        catch
        {
            return null;
        }
        var now = FindTouchpad();
        return now.Count > 0 && now.TrueForAll(p => p.Enabled == enable) ? enable : null;
    }
}
