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
    // Nothing is written to the keyboard's profiles. Keys are handed back with the reset commands, and the keyboard then shows its profile's own lighting again.
    //
    // With "Just the key", the keyboard's own lock indicator (set in Wootility) is used. But the keyboard turns its lock indicators off while an app controls its lighting,
    //      so while a group option is drawn, the lock keys set to "Just the key" are drawn here too, in their own colors.
    // A group whose current color is tied to the standard color shows the keyboard's profile lighting instead of a color.
    // The brightness setting dims only the colors drawn here, unless they're set to keep the profile's brightness. The profile lighting keeps the brightness set in Wootility.
    //
    // All device I/O runs on one worker thread, since each command waits for the keyboard's answer.
    internal static class WootingController
    {
        private const int ResponseTimeoutMs = 250;
        private const int ManyKeysToReset = 32; // When more keys than this go back to the profile, resetting all keys and redrawing the rest takes fewer commands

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

        public static bool IsAttached => _isAttached;

        // Opens the keyboard's configuration interface, clears colors left by an earlier run that didn't exit cleanly, then draws the current colors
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

            if (releaseControl && _controlTaken)
                SendCommand(WootingProtocol.BuildCommand(_device, WootingProtocol.CommandResetAll));

            _device.Dispose();
            _device = null;
            _controlTaken = false;
            _fullFrameShown = false;
            _shownKeyColors.Clear();
        }

        private static void Render()
        {
            if (_device == null || !_isAttached)
                return;

            (Dictionary<byte, Color> wanted, bool fullKeyboard) = GetWantedKeyColors();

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

        // The color of each key to override, from the group settings and lock key states.
        // Later keys in KeyGroups.LayerOrder are drawn over earlier ones, so Caps Lock's full keyboard option covers the other groups
        private static (Dictionary<byte, Color> wanted, bool fullKeyboard) GetWantedKeyColors()
        {
            Dictionary<byte, Color> wanted = [];
            bool fullKeyboard = false;
            int brightness = MainWindow.CurrentConfig.WootingUseProfileBrightness ? 100 : MainWindow.CurrentConfig.Brightness;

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

                color = ApplyBrightness(color, brightness);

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
                        wanted[keyPosition] = ApplyBrightness(color, brightness);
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
        // If the keyboard doesn't answer a command, that command is not waited for again, and a short pause is used instead
        private static void SendCommand(byte[] report)
        {
            if (_device == null)
                return;

            byte command = report[3];
            _device.FlushInput();

            if (!_device.SendFeatureReport(report))
            {
                Logging.WriteDebug($"Wooting: Sending command {command} failed. Error: {Marshal.GetLastWin32Error()}");
                return;
            }

            if (_commandsWithoutAnswer.Contains(command))
            {
                PauseBriefly();
                return;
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
                    return;
            }

            _commandsWithoutAnswer.Add(command);
            Logging.WriteDebug($"Wooting: No answer to command {command}, so it won't be waited for again.");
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
