using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace LeoAccess.Windows;

/// <summary>
/// SYSTEM helper that runs on the secure (UAC/Winlogon) desktop and forwards Controller
/// mouse/keyboard events into it. A normal user-session process cannot SendInput into the
/// secure desktop; the Agent therefore starts this pump through the secure-desktop service
/// and speaks to it over a per-session named pipe.
/// </summary>
public static class SecureDesktopInputPump
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseXDown = 0x0080;
    private const uint MouseXUp = 0x0100;
    private const uint MouseWheel = 0x0800;
    private const uint MouseHWheel = 0x1000;
    private const uint MouseVirtualDesk = 0x4000;
    private const uint MouseAbsolute = 0x8000;
    private const uint XButton1 = 0x0001;
    private const uint XButton2 = 0x0002;

    private const uint KeyExtended = 0x0001;
    private const uint KeyUp = 0x0002;
    private const uint KeyUnicode = 0x0004;

    public static string PipeNameForSession(int sessionId, string desktopName = "Winlogon")
    {
        var desktop = string.Equals(desktopName, "Default", StringComparison.OrdinalIgnoreCase)
            ? "Default"
            : "Winlogon";
        return $"LeoAccess.SecureInput.{sessionId}.{desktop}";
    }

    /// <summary>Runs inside the helper process created on the secure desktop.</summary>
    public static int Run(string pipeName, string authToken)
    {
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(authToken))
            return 2;

        try
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

            using var pipe = NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.In,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                4096,
                4096,
                security);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try
            {
                pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return 0;
            }

            using var reader = new StreamReader(pipe, Encoding.UTF8);
            var auth = reader.ReadLine();
            if (!string.Equals(auth, "AUTH " + authToken, StringComparison.Ordinal))
                return 4;

            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (!TryApply(line))
                    return 3;
            }
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "LeoAccess");
                Directory.CreateDirectory(directory);
                File.AppendAllText(
                    Path.Combine(directory, "secure-input-diagnostics.log"),
                    $"{DateTimeOffset.Now:O} pump error: {ex}{Environment.NewLine}");
            }
            catch
            {
                // Diagnostics must never break the pump.
            }
            return 1;
        }
    }

    private static bool TryApply(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return true;

        switch (parts[0].ToUpperInvariant())
        {
            case "PING":
                return true;

            case "M" when parts.Length >= 3:
                return SendMouseMove(ParseInt(parts[1]), ParseInt(parts[2]));

            case "R" when parts.Length >= 3:
                return SendMouseRelative(ParseInt(parts[1]), ParseInt(parts[2]));

            case "B" when parts.Length >= 5:
                return SendMouseButton(
                    ParseInt(parts[1]),
                    string.Equals(parts[2], "up", StringComparison.OrdinalIgnoreCase),
                    ParseInt(parts[3]),
                    ParseInt(parts[4]));

            case "W" when parts.Length >= 3:
                return SendMouseWheel(ParseInt(parts[1]), ParseInt(parts[2]) != 0);

            case "K" when parts.Length >= 4:
                return SendKeyboard(
                    (ushort)ParseInt(parts[1]),
                    (ushort)ParseInt(parts[2]),
                    string.Equals(parts[3], "up", StringComparison.OrdinalIgnoreCase),
                    parts.Length >= 5 && ParseInt(parts[4]) != 0);

            case "U" when parts.Length >= 2:
                return SendUnicode((ushort)ParseInt(parts[1]));

            default:
                return true;
        }
    }

    private static int ParseInt(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private static bool SendMouseMove(int x, int y) =>
        SendMouse(new MouseInput
        {
            X = Math.Clamp(x, 0, 65535),
            Y = Math.Clamp(y, 0, 65535),
            Flags = MouseMove | MouseAbsolute | MouseVirtualDesk
        });

    private static bool SendMouseRelative(int dx, int dy) =>
        SendMouse(new MouseInput
        {
            X = dx,
            Y = dy,
            Flags = MouseMove
        });

    private static bool SendMouseButton(int button, bool isUp, int x, int y)
    {
        uint flag;
        uint data = 0;
        switch (button)
        {
            case 1: flag = isUp ? MouseLeftUp : MouseLeftDown; break;
            case 2: flag = isUp ? MouseRightUp : MouseRightDown; break;
            case 3: flag = isUp ? MouseMiddleUp : MouseMiddleDown; break;
            case 4: flag = isUp ? MouseXUp : MouseXDown; data = XButton1; break;
            case 5: flag = isUp ? MouseXUp : MouseXDown; data = XButton2; break;
            default: return false;
        }

        return SendMouse(new MouseInput
        {
            X = Math.Clamp(x, 0, 65535),
            Y = Math.Clamp(y, 0, 65535),
            MouseData = data,
            Flags = flag | MouseMove | MouseAbsolute | MouseVirtualDesk
        });
    }

    private static bool SendMouseWheel(int delta, bool horizontal) =>
        SendMouse(new MouseInput
        {
            MouseData = unchecked((uint)delta),
            Flags = horizontal ? MouseHWheel : MouseWheel
        });

    private static bool SendKeyboard(ushort virtualKey, ushort scanCode, bool isUp, bool extended)
    {
        uint flags = 0;
        if (isUp) flags |= KeyUp;
        if (extended) flags |= KeyExtended;
        return Send(new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = virtualKey,
                    ScanCode = scanCode,
                    Flags = flags
                }
            }
        });
    }

    private static bool SendUnicode(ushort character)
    {
        var down = new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = 0,
                    ScanCode = character,
                    Flags = KeyUnicode
                }
            }
        };
        var up = down;
        up.Union.Keyboard.Flags = KeyUnicode | KeyUp;
        return Send(down) && Send(up);
    }

    private static bool SendMouse(MouseInput mouse) =>
        Send(new Input
        {
            Type = InputMouse,
            Union = new InputUnion { Mouse = mouse }
        });

    private static bool Send(Input input)
    {
        try
        {
            Input[] inputs = [input];
            return SendInput(1, inputs, Marshal.SizeOf<Input>()) == 1;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint numberOfInputs, [In] Input[] inputs, int sizeOfInputStructure);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }
}
