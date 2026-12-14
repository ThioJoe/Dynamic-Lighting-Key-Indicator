using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Dynamic_Lighting_Key_Indicator
{
    // Shows the lock key colors on a Wooting keyboard by temporarily overriding key colors, with the same commands the Wooting RGB SDK uses.
    // Nothing is saved to the keyboard's profiles. Keys are handed back with the reset commands, and the keyboard then shows its profile's own lighting again.
    //
    // With "Just the key", the keyboard's own lock indicator (set in Wootility) is used. But the keyboard turns its lock indicators off while an app controls its lighting,
    //      so while a group option is drawn, the lock keys set to "Just the key" are drawn here too, in their own colors.
    // A group whose current color is tied to the standard color shows the keyboard's profile lighting instead of a color.
    // The brightness setting dims only the colors drawn here, unless they're set to keep the profile's brightness. The profile lighting keeps the brightness set in Wootility.
    // But while Caps Lock's full keyboard option is shown, every key except Num Lock and Scroll Lock is drawn here, so the setting changes the keyboard's own brightness instead.
    //      That way 100% is the keyboard's maximum, instead of the profile's brightness, though it's limited to 95% unless the profile is set higher (see MaxBrightnessPercent).
    //      If Num Lock or Scroll Lock show the profile lighting, they get that brightness too.
    //      The change isn't saved, and the profile's brightness is set back afterwards.
    //
    // All device I/O runs on one worker thread, since each command waits for the keyboard's answer.
    internal static class WootingController
    {
        private const int ResponseTimeoutMs = 250;
        private const int ManyKeysToReset = 32; // When more keys than this go back to the profile, resetting all keys and redrawing the rest takes fewer commands
        private const int MaxBrightnessPercent = 95; // Wootility warns about brightness above this unless the included cable, or another that can supply enough power, is used. Not applied if the profile is already set higher

        private static readonly BlockingCollection<Action> _work = new();
        private static readonly System.Threading.Lock _workerLock = new();
        private static Thread? _workerThread;
        private static int _refreshQueued = 0;
        private static volatile bool _isAttached = false;

        // The fields below are only used on the worker thread
        private static WootingHidDevice? _device;
        private static int _boardColumns = WootingProtocol.MatrixColumns;
        private static bool _controlTaken = false;   // Whether the init command was sent and our colors may be showing
        private static bool _fullFrameShown = false; // Whether the last update was a full keyboard color frame
        private static readonly Dictionary<byte, Color> _shownKeyColors = []; // Keys currently showing our color, by key position
        private static readonly HashSet<byte> _commandsWithoutAnswer = [];    // Commands this keyboard didn't answer, which aren't waited for anymore
        private static int? _keyboardBrightness = null;     // The slider percentage the keyboard's brightness was set from, or null while it has the profile's brightness
        private static byte[]? _profileCore = null;         // The profile's RGB settings, as read when the brightness was changed
        private static bool _brightnessUnavailable = false; // Whether changing the keyboard's brightness failed, so the colors are dimmed instead

        public static bool IsAttached => _isAttached;

        // Opens the keyboard's configuration interface, clears colors (and a brightness) left by an earlier run that didn't exit cleanly, then draws the current colors
        public static Task<bool> AttachAsync(string devicePath)
        {
            TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _isAttached = false;

            Enqueue(() =>
            {
                CloseDevice(releaseControl: true);

                WootingHidDevice? device = WootingHidDevice.Open(devicePath);
                if (device == null)
                {
                    result.SetResult(false);
                    return;
                }

                _device = device;
                _boardColumns = WootingProtocol.GetModel(WootingProtocol.GetProductId(devicePath) ?? 0).Columns;
                _commandsWithoutAnswer.Clear();
                _brightnessUnavailable = false;

                // An earlier run that didn't exit cleanly could also have left the brightness changed. That's only possible with these settings, so otherwise the brightness is left alone
                if (KeyGroups.GetScope(VK.CapsLock) == LockKeyLightingScope.FullKeyboard && !MainWindow.CurrentConfig.WootingUseProfileBrightness)
                    RestoreProfileBrightness();
                SendCommand(WootingProtocol.BuildCommand(device, WootingProtocol.CommandResetAll));

                _isAttached = true;
                Render();
                result.SetResult(true);
            });

            return result.Task;
        }

        // Redraws from the current settings and lock key states. Calls made while an update is already waiting are combined into it
        public static void Refresh()
        {
            if (!_isAttached)
                return;
            if (Interlocked.Exchange(ref _refreshQueued, 1) == 1)
                return;

            Enqueue(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                Render();
            });
        }

        // Hands all keys back to the keyboard's own lighting and closes the device
        public static void Detach()
        {
            _isAttached = false;
            if (_workerThread == null)
                return;

            Enqueue(() => CloseDevice(releaseControl: true));
        }

        // For when the app closes. Waits briefly so the keyboard is reset before the process exits
        public static void Shutdown()
        {
            _isAttached = false;
            if (_workerThread == null)
                return;

            ManualResetEventSlim done = new(false);
            Enqueue(() =>
            {
                CloseDevice(releaseControl: true);
                done.Set();
            });
            done.Wait(TimeSpan.FromSeconds(2));
        }

        // ------------------------------------------ Worker thread ------------------------------------------

        private static void Enqueue(Action action)
        {
            lock (_workerLock)
            {
                if (_workerThread == null)
                {
                    _workerThread = new Thread(WorkerLoop) { IsBackground = true, Name = "WootingLighting" };
                    _workerThread.Start();
                }
            }
            _work.Add(action);
        }

        private static void WorkerLoop()
        {
            foreach (Action action in _work.GetConsumingEnumerable())
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Logging.WriteDebug($"Wooting: Error while updating the keyboard: {ex}");
                }
            }
        }

        private static void CloseDevice(bool releaseControl)
        {
            if (_device == null)
                return;

            if (releaseControl && _keyboardBrightness != null)
                RestoreProfileBrightness();
            if (releaseControl && _controlTaken)
                SendCommand(WootingProtocol.BuildCommand(_device, WootingProtocol.CommandResetAll));

            _device.Dispose();
            _device = null;
            _controlTaken = false;
            _fullFrameShown = false;
            _shownKeyColors.Clear();
            _keyboardBrightness = null;
            _profileCore = null;
        }

        private static void Render()
        {
            if (_device == null || !_isAttached)
                return;

            (Dictionary<byte, Color> wanted, bool fullKeyboard) = GetWantedKeyColors();

            // With the full keyboard option, the slider sets the keyboard's brightness. It's changed before the colors, in case changing it affects colors that are showing.
            // Otherwise the keyboard has the profile's brightness, and the slider dims the colors instead
            bool useSlider = !MainWindow.CurrentConfig.WootingUseProfileBrightness;
            int? keyboardBrightness = fullKeyboard && useSlider && !_brightnessUnavailable ? MainWindow.CurrentConfig.Brightness : null;
            if (keyboardBrightness == null && _keyboardBrightness != null)
            {
                RestoreProfileBrightness();
            }
            else if (keyboardBrightness != null && keyboardBrightness != _keyboardBrightness && !SetKeyboardBrightness(keyboardBrightness.Value))
            {
                Logging.WriteDebug("Wooting: Could not change the keyboard's brightness, so the colors are dimmed instead.");
                _brightnessUnavailable = true;
                if (_keyboardBrightness != null)
                    RestoreProfileBrightness();
            }

            if (useSlider && _keyboardBrightness == null)
            {
                foreach (byte key in wanted.Keys.ToList())
                    wanted[key] = ApplyBrightness(wanted[key], MainWindow.CurrentConfig.Brightness);
            }

            // Nothing to show, so hand everything back to the keyboard
            if (wanted.Count == 0)
            {
                if (_controlTaken)
                    ResetAll();
                return;
            }

            if (fullKeyboard)
            {
                ShowFullFrame(wanted);
                return;
            }

            // Coming from the full keyboard frame, everything goes back to the profile first, then the remaining groups are drawn key by key
            if (_fullFrameShown)
                ResetAll();

            List<byte> keysToReset = _shownKeyColors.Keys.Where(key => !wanted.ContainsKey(key)).ToList();
            if (keysToReset.Count > ManyKeysToReset)
            {
                ResetAll();
                keysToReset.Clear();
            }

            foreach (byte key in keysToReset)
            {
                SendCommand(WootingProtocol.BuildCommand(_device, WootingProtocol.CommandSingleReset, p3: key));
                _shownKeyColors.Remove(key);
            }

            foreach ((byte key, Color color) in wanted)
            {
                if (_shownKeyColors.TryGetValue(key, out Color shownColor) && shownColor == color)
                    continue;

                TakeControl();
                SendCommand(WootingProtocol.BuildCommand(_device, WootingProtocol.CommandSingleColor, p0: key, p1: color.R, p2: color.G, p3: color.B));
                _shownKeyColors[key] = color;
            }
        }

        // Sends one frame with every key's color, which is faster than setting most of the keyboard key by key
        private static void ShowFullFrame(Dictionary<byte, Color> wanted)
        {
            if (_device == null)
                return;

            Color[] colors = new Color[WootingProtocol.MatrixRows * WootingProtocol.MatrixColumns];
            foreach ((byte key, Color color) in wanted)
                colors[((key >> 5) * WootingProtocol.MatrixColumns) + (key & 0x1F)] = color;

            List<byte[]>? reports = WootingProtocol.BuildColorFrame(_device, colors);
            if (reports == null)
            {
                Logging.WriteDebug("Wooting: The keyboard's output reports are too small for a color frame.");
                return;
            }

            TakeControl();
            foreach (byte[] report in reports)
            {
                if (!_device.WriteOutputReport(report))
                {
                    Logging.WriteDebug("Wooting: Sending the color frame failed.");
                    return;
                }
            }

            // The Num Lock and Scroll Lock keys aren't part of the full keyboard option. Unless their own setting colors them, they go back to the keyboard's lighting
            foreach (byte key in new[] { WootingProtocol.NumLockKey, GetScrollLockKey() })
            {
                if (!wanted.ContainsKey(key) && (key & 0x1F) < _boardColumns)
                    SendCommand(WootingProtocol.BuildCommand(_device, WootingProtocol.CommandSingleReset, p3: key));
            }

            _shownKeyColors.Clear();
            foreach ((byte key, Color color) in wanted)
                _shownKeyColors[key] = color;
            _fullFrameShown = true;
        }

        private static void TakeControl()
        {
            if (_controlTaken || _device == null)
                return;

            SendCommand(WootingProtocol.BuildCommand(_device, WootingProtocol.CommandColorInit));
            _controlTaken = true;
        }

        private static void ResetAll()
        {
            if (_device == null)
                return;

            SendCommand(WootingProtocol.BuildCommand(_device, WootingProtocol.CommandResetAll));
            _controlTaken = false;
            _fullFrameShown = false;
            _shownKeyColors.Clear();
        }

        // Changes the keyboard's brightness to a slider percentage without saving it, by writing back the profile's RGB settings with only the brightness changed.
        // It's limited to MaxBrightnessPercent, unless the profile's own brightness is already higher. Returns false if it couldn't be changed
        private static bool SetKeyboardBrightness(int percent)
        {
            byte[]? core = ReadProfileCore();
            if (core == null)
                return false;

            byte profileBrightness = WootingProtocol.GetCoreBrightness(core) ?? 0;
            int limit = WootingProtocol.BrightnessToPercent(profileBrightness) > MaxBrightnessPercent ? 100 : MaxBrightnessPercent;
            byte brightness = WootingProtocol.PercentToBrightness(Math.Min(percent, limit));
            byte[]? changedCore = WootingProtocol.SetCoreBrightness(core, brightness);
            if (changedCore == null || !WriteProfileCore(changedCore))
                return false;

            _profileCore = core;
            _keyboardBrightness = percent;
            Logging.WriteDebug($"Wooting: Set the keyboard's brightness to {brightness} for {percent}% (the profile's is {profileBrightness}).");
            return true;
        }

        // Sets the keyboard back to the profile's saved brightness, by writing back the profile's RGB settings as the keyboard returns them.
        // They're read again in case the profile was switched. If that fails, the ones read when the brightness was changed are used
        private static void RestoreProfileBrightness()
        {
            byte[]? core = ReadProfileCore() ?? _profileCore;
            if (core == null || !WriteProfileCore(core))
                Logging.WriteDebug("Wooting: Could not set the keyboard back to the profile's brightness.");

            _keyboardBrightness = null;
            _profileCore = null;
        }

        // Reads the profile's saved RGB settings. Returns null if the keyboard doesn't answer, or the answer doesn't have the expected layout
        private static byte[]? ReadProfileCore()
        {
            if (_device == null)
                return null;

            byte[]? answer = SendCommand(WootingProtocol.BuildCommand(_device, WootingProtocol.CommandGetRgbProfileCore));
            byte[]? core = answer == null ? null : WootingProtocol.GetResponseData(_device, answer);
            if (core == null || WootingProtocol.GetCoreBrightness(core) == null)
            {
                Logging.WriteDebug("Wooting: Could not read the profile's RGB settings.");
                return null;
            }
            return core;
        }

        private static bool WriteProfileCore(byte[] core)
        {
            if (_device == null)
                return false;

            List<byte[]>? reports = WootingProtocol.BuildRgbProfileCoreReports(_device, core);
            if (reports == null)
                return false;

            foreach (byte[] report in reports)
            {
                if (!_device.WriteOutputReport(report))
                    return false;
            }
            return true;
        }

        // The color of each key to override, from the group settings and lock key states, before the brightness setting is applied.
        // Later keys in KeyGroups.LayerOrder are drawn over earlier ones, so Caps Lock's full keyboard option covers the other groups
        private static (Dictionary<byte, Color> wanted, bool fullKeyboard) GetWantedKeyColors()
        {
            Dictionary<byte, Color> wanted = [];
            bool fullKeyboard = false;

            foreach (VK key in KeyGroups.LayerOrder)
            {
                LockKeyLightingScope scope = KeyGroups.GetScope(key);
                if (scope == LockKeyLightingScope.KeyOnly)
                    continue;

                if (MainWindow.CurrentConfig.GetMonitoredKey(key) is not MonitoredKey monitoredKey)
                    continue;

                (Color color, bool tiedToStandard) = KeyGroups.GetStateColor(monitoredKey, standardColor: default);
                if (tiedToStandard)
                    continue;

                if (scope == LockKeyLightingScope.FullKeyboard)
                    fullKeyboard = true;

                foreach (byte keyPosition in WootingProtocol.GetGroupKeys(scope, _boardColumns, GetScrollLockKey()))
                    wanted[keyPosition] = color;
            }

            // While a group is drawn, the keyboard's own lock indicators are off, so the lock keys set to "Just the key" are drawn too.
            // No group covers another lock key's own key, so the order doesn't matter here
            if (wanted.Count > 0)
            {
                foreach (VK key in KeyGroups.LayerOrder)
                {
                    if (KeyGroups.GetScope(key) != LockKeyLightingScope.KeyOnly || MainWindow.CurrentConfig.GetMonitoredKey(key) is not MonitoredKey monitoredKey)
                        continue;

                    (Color color, bool tiedToStandard) = KeyGroups.GetStateColor(monitoredKey, standardColor: default);
                    byte keyPosition = GetLockKeyPosition(key);
                    if (!tiedToStandard && (keyPosition & 0x1F) < _boardColumns)
                        wanted[keyPosition] = color;
                }
            }

            return (wanted, fullKeyboard);
        }

        private static byte GetLockKeyPosition(VK key)
        {
            return key switch
            {
                VK.CapsLock => WootingProtocol.CapsLockKey,
                VK.NumLock => WootingProtocol.NumLockKey,
                _ => GetScrollLockKey()
            };
        }

        // Scales a color by the brightness setting, in percent
        internal static Color ApplyBrightness(Color color, int brightnessPercent)
        {
            int percent = Math.Clamp(brightnessPercent, 0, 100);
            return Color.FromArgb(color.A, (byte)((color.R * percent + 50) / 100), (byte)((color.G * percent + 50) / 100), (byte)((color.B * percent + 50) / 100));
        }

        // Wooting boards have Scroll Lock to the right of Pause, unless the two were swapped in Wootility and the setting for that is on
        private static byte GetScrollLockKey()
        {
            return MainWindow.CurrentConfig.WootingScrollLockPauseSwapped ? WootingProtocol.ScrollLockKeySwapped : WootingProtocol.ScrollLockKey;
        }

        // Sends a command and waits for the keyboard's answer like the SDK does, so commands aren't sent faster than the keyboard handles them.
        // If the keyboard doesn't answer a command, that command is not waited for again, and a short pause is used instead.
        // Returns the input report with the answer, or null if there wasn't one
        private static byte[]? SendCommand(byte[] report)
        {
            if (_device == null)
                return null;

            byte command = report[3];
            _device.FlushInput();

            if (!_device.SendFeatureReport(report))
            {
                Logging.WriteDebug($"Wooting: Sending command {command} failed. Error: {Marshal.GetLastWin32Error()}");
                return null;
            }

            if (_commandsWithoutAnswer.Contains(command))
            {
                PauseBriefly();
                return null;
            }

            byte[] input = new byte[_device.InputReportLength];
            long deadline = Environment.TickCount64 + ResponseTimeoutMs;
            while (true)
            {
                int remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 0)
                    break;

                int bytesRead = _device.ReadInputReport(input, remaining);
                if (bytesRead <= 0)
                    break;

                // Other programs talking to the keyboard (like Wootility) cause other input reports, which are skipped
                if (WootingProtocol.IsResponseTo(_device, input, bytesRead, command))
                    return input;
            }

            _commandsWithoutAnswer.Add(command);
            Logging.WriteDebug($"Wooting: No answer to command {command}, so it won't be waited for again.");
            return null;
        }

        // About 2 milliseconds. Thread.Sleep(1) can take around 15 ms on Windows, which adds up over many keys
        private static void PauseBriefly()
        {
            long end = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 500);
            while (Stopwatch.GetTimestamp() < end)
                Thread.SpinWait(100);
        }
    }
}
