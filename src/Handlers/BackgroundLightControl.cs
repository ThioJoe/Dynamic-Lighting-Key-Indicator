using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.ApplicationModel;
using Windows.Devices.Lights;

namespace Dynamic_Lighting_Key_Indicator
{
    // Tells whether the attached Dynamic Lighting device can be controlled while this app is in the background, which is how it normally runs.
    // LampArray.IsAvailable doesn't tell that while this app is in the foreground, because by default Windows lets the foreground app control the lights,
    //      wherever the app is in the "Background light control" list of the Dynamic Lighting settings.
    internal static class BackgroundLightControl
    {
        private static readonly Lock _lock = new();

        // The attached device's LampArray.IsAvailable as last seen while another app was in the foreground. Null if not seen yet
        private static bool? availableInBackground = null;

        // To call when a device gets attached or detached, since what was seen before doesn't apply to it
        public static void ForgetDevice()
        {
            lock (_lock)
            {
                availableInBackground = null;
            }
        }

        // Takes note of whether the device is available, if another app is in the foreground. Returns true if that is different from what was known
        public static bool NoteAvailabilityIfInBackground(LampArray lampArray)
        {
            return NoteAvailabilityIfInBackground(lampArray.IsAvailable);
        }

        private static bool NoteAvailabilityIfInBackground(bool isAvailable)
        {
            if (!IsAnotherAppInForeground())
                return false;

            lock (_lock)
            {
                if (availableInBackground == isAvailable)
                    return false;

                availableInBackground = isAvailable;
                return true;
            }
        }

        // Whether the device can be controlled while this app is in the background, as far as can be told
        public static bool IsControllableInBackground(LampArray lampArray)
        {
            bool isAvailable = lampArray.IsAvailable;
            NoteAvailabilityIfInBackground(isAvailable);

            // Not even with this app in the foreground, if that's where it is
            if (!isAvailable)
                return false;

            bool? seenInBackground;
            lock (_lock)
            {
                seenInBackground = availableInBackground;
            }

            if (seenInBackground == true)
                return true;

            // Being available now may only be because this app is in the foreground. Then go by the list in the settings, and failing that by what was seen in the background.
            // The list comes first because it's known before this app was ever in the background,
            //      and because the device also isn't available in the background while another app controls the lights from the foreground.
            return IsThisAppAtTopOfList(lampArray.DeviceId) ?? seenInBackground != false;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        // Whether the window in the foreground belongs to another app. False if there is none at the moment, like while switching between windows, since that doesn't tell
        private static bool IsAnotherAppInForeground()
        {
            IntPtr foregroundWindow = GetForegroundWindow();
            if (foregroundWindow == IntPtr.Zero)
                return false;

            _ = GetWindowThreadProcessId(foregroundWindow, out uint processId);
            return processId != 0 && processId != (uint)Environment.ProcessId;
        }

        // ---------------------------- The "Background light control" list ----------------------------

        // Windows has no API for the list. It keeps it in the registry, once for all devices and once for each device, in a key named "Providers":
        //      Values named 1, 2, 3 and so on from the top of the list, each with an app's package family name,
        //      or "WindowsLighting" for the "Dynamic Lighting Background Controller" of Windows itself.
        private const string LightingKeyPath = @"Software\Microsoft\Lighting";
        private const string ListKeyName = "Providers";

        // Whether this app is at the top of the device's list. Null if that can't be told
        private static bool? IsThisAppAtTopOfList(string deviceId)
        {
            try
            {
                List<string>? apps = ReadList(deviceId);
                if (apps == null)
                {
                    Logging.WriteDebug("No background light control list found in the registry.");
                    return null;
                }

                string thisApp = Package.Current.Id.FamilyName;
                int index = apps.FindIndex(app => app.Equals(thisApp, StringComparison.OrdinalIgnoreCase));
                Logging.WriteDebug($"Background light control list: {string.Join(", ", apps)}. This app's place in it: {(index >= 0 ? (index + 1).ToString() : "None")}");

                // Without this app in the list, the list doesn't tell
                if (index < 0)
                    return null;

                return index == 0;
            }
            catch (Exception ex)
            {
                Logging.WriteDebug("Failed to check the background light control list: " + ex.Message);
                return null;
            }
        }

        // The apps in the device's list, from the top. Null if there is no list
        private static List<string>? ReadList(string deviceId)
        {
            using RegistryKey? lightingKey = Registry.CurrentUser.OpenSubKey(LightingKeyPath);
            if (lightingKey == null)
                return null;

            // A device's key is named like its ID, without the \\?\ at the start. If the device has no list of its own, use the one for all devices
            string deviceKeyName = deviceId.StartsWith(@"\\?\", StringComparison.Ordinal) ? deviceId[4..] : deviceId;
            using RegistryKey? listKey = lightingKey.OpenSubKey($@"Devices\{deviceKeyName}\{ListKeyName}") ?? lightingKey.OpenSubKey(ListKeyName);
            if (listKey == null)
                return null;

            SortedDictionary<int, string> apps = [];
            foreach (string valueName in listKey.GetValueNames())
            {
                if (int.TryParse(valueName, NumberStyles.None, CultureInfo.InvariantCulture, out int position) && listKey.GetValue(valueName) is string app)
                    apps[position] = app;
            }

            return apps.Count > 0 ? [.. apps.Values] : null;
        }
    }
}
