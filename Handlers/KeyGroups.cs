using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Devices.Lights;
using Windows.System;

namespace Dynamic_Lighting_Key_Indicator
{
    // Handles the options for a lock key's color to apply to a group of keys, instead of only to the key itself.
    // The colors of the lock keys are layered in the order below, so a later key's group is drawn over an earlier key's group.
    // This way Caps Lock's full keyboard option covers the numpad and navigation groups, but not the Num Lock and Scroll Lock keys themselves.
    internal static class KeyGroups
    {
        internal static readonly VK[] LayerOrder = [VK.ScrollLock, VK.NumLock, VK.CapsLock];

        // Options of each lock key's dropdown, in the order they are listed in the GUI
        private static readonly LockKeyLightingScope[] CapsLockOptions = [LockKeyLightingScope.KeyOnly, LockKeyLightingScope.LeftSide, LockKeyLightingScope.FullKeyboard];
        private static readonly LockKeyLightingScope[] NumLockOptions = [LockKeyLightingScope.KeyOnly, LockKeyLightingScope.Numpad];
        private static readonly LockKeyLightingScope[] ScrollLockOptions = [LockKeyLightingScope.KeyOnly, LockKeyLightingScope.NavCluster];

        private static LockKeyLightingScope[] GetOptions(VK key)
        {
            return key switch
            {
                VK.CapsLock => CapsLockOptions,
                VK.NumLock => NumLockOptions,
                VK.ScrollLock => ScrollLockOptions,
                _ => [LockKeyLightingScope.KeyOnly]
            };
        }

        public static LockKeyLightingScope ScopeFromIndex(VK key, int index)
        {
            LockKeyLightingScope[] options = GetOptions(key);
            if (index < 0 || index >= options.Length)
                return LockKeyLightingScope.KeyOnly;
            return options[index];
        }

        public static int IndexFromScope(VK key, LockKeyLightingScope scope)
        {
            int index = Array.IndexOf(GetOptions(key), scope);
            return index < 0 ? 0 : index;
        }

        // The current setting for a lock key. Anything that isn't an option for that key (such as from a hand edited config file) counts as the key only
        public static LockKeyLightingScope GetScope(VK key)
        {
            UserConfig config = MainWindow.CurrentConfig;
            LockKeyLightingScope scope = key switch
            {
                VK.CapsLock => config.CapsLockScope,
                VK.NumLock => config.NumLockScope,
                VK.ScrollLock => config.ScrollLockScope,
                _ => LockKeyLightingScope.KeyOnly
            };
            return GetOptions(key).Contains(scope) ? scope : LockKeyLightingScope.KeyOnly;
        }

        public static bool AnyGroupScope()
        {
            return LayerOrder.Any(key => GetScope(key) != LockKeyLightingScope.KeyOnly);
        }

        // Called when one of the dropdowns changes. Saves the setting, then redraws the colors on whichever device is attached
        public static void ApplyScopeSetting(VK key, int index)
        {
            UserConfig.StandaloneSettings setting = key switch
            {
                VK.CapsLock => UserConfig.StandaloneSettings.CapsLockScope,
                VK.NumLock => UserConfig.StandaloneSettings.NumLockScope,
                _ => UserConfig.StandaloneSettings.ScrollLockScope
            };

            // This updates the current config right away, before it writes to the file
            _ = UserConfig.UpdateConfigFile_SpecificSetting_Async(
                setting: setting,
                configSavedOnDisk: MainWindow.SavedConfig,
                currentConfig: MainWindow.CurrentConfig,
                value: ScopeFromIndex(key, index)
            );

            ColorSetter.SetProperColorsEveryKey_ToKeyboard();
            WootingController.Refresh();
        }

        // The color a lock key currently shows, and whether that color is tied to the standard color.
        // A tied color means the key's group shows the keyboard's normal colors, so the group isn't drawn over other groups
        public static (Color color, bool tiedToStandard) GetStateColor(MonitoredKey key, Color standardColor)
        {
            bool isOn = key.IsOn();
            bool tied = isOn ? key.onColorTiedToStandard : key.offColorTiedToStandard;

            if (tied)
                return (standardColor, true);
            else
                return (ColorSetter.RGBTuple_To_ColorObj(isOn ? key.onColor : key.offColor), false);
        }

        // ----------------------------------- Dynamic Lighting (LampArray) -----------------------------------

        // Keys of the left side group: The function row and the main typing keys
        private static readonly VirtualKey[] LeftSideKeys =
        [
            VirtualKey.Escape, VirtualKey.F1, VirtualKey.F2, VirtualKey.F3, VirtualKey.F4, VirtualKey.F5, VirtualKey.F6,
            VirtualKey.F7, VirtualKey.F8, VirtualKey.F9, VirtualKey.F10, VirtualKey.F11, VirtualKey.F12,
            VirtualKey.Number0, VirtualKey.Number1, VirtualKey.Number2, VirtualKey.Number3, VirtualKey.Number4,
            VirtualKey.Number5, VirtualKey.Number6, VirtualKey.Number7, VirtualKey.Number8, VirtualKey.Number9,
            VirtualKey.A, VirtualKey.B, VirtualKey.C, VirtualKey.D, VirtualKey.E, VirtualKey.F, VirtualKey.G, VirtualKey.H, VirtualKey.I,
            VirtualKey.J, VirtualKey.K, VirtualKey.L, VirtualKey.M, VirtualKey.N, VirtualKey.O, VirtualKey.P, VirtualKey.Q, VirtualKey.R,
            VirtualKey.S, VirtualKey.T, VirtualKey.U, VirtualKey.V, VirtualKey.W, VirtualKey.X, VirtualKey.Y, VirtualKey.Z,
            (VirtualKey)0xC0, // VK_OEM_3 - Tilde/Grave/Backtick key
            (VirtualKey)0xBD, // VK_OEM_MINUS
            (VirtualKey)0xBB, // VK_OEM_PLUS
            (VirtualKey)0xDB, // VK_OEM_4 - LeftBracket
            (VirtualKey)0xDD, // VK_OEM_6 - RightBracket
            (VirtualKey)0xDC, // VK_OEM_5 - Backslash
            (VirtualKey)0xBA, // VK_OEM_1 - Semicolon/Colon key
            (VirtualKey)0xDE, // VK_OEM_7 - Quote
            (VirtualKey)0xBC, // VK_OEM_COMMA
            (VirtualKey)0xBE, // VK_OEM_PERIOD
            (VirtualKey)0xBF, // VK_OEM_2 - ForwardSlash
            (VirtualKey)0xE2, // VK_OEM_102 - Extra key on ISO keyboards
            VirtualKey.Back, VirtualKey.Tab, VirtualKey.CapitalLock, VirtualKey.Space,
            VirtualKey.Shift, VirtualKey.LeftShift, VirtualKey.RightShift,
            VirtualKey.Control, VirtualKey.LeftControl, VirtualKey.RightControl,
            VirtualKey.Menu, VirtualKey.LeftMenu, VirtualKey.RightMenu,
            VirtualKey.LeftWindows, VirtualKey.RightWindows, VirtualKey.Application,
        ];

        // Numpad keys whose key codes aren't used by any other key
        private static readonly VirtualKey[] NumpadKeys =
        [
            VirtualKey.NumberKeyLock, VirtualKey.Divide, VirtualKey.Multiply, VirtualKey.Subtract, VirtualKey.Add,
            VirtualKey.NumberPad0, VirtualKey.NumberPad1, VirtualKey.NumberPad2, VirtualKey.NumberPad3, VirtualKey.NumberPad4,
            VirtualKey.NumberPad5, VirtualKey.NumberPad6, VirtualKey.NumberPad7, VirtualKey.NumberPad8, VirtualKey.NumberPad9,
            VirtualKey.Decimal, VirtualKey.Separator,
            VirtualKey.Clear, // Numpad 5 on keyboards that report the numpad keys by their Num Lock off function
        ];

        // Navigation group keys whose key codes aren't used by any other key
        private static readonly VirtualKey[] NavClusterKeys =
        [
            VirtualKey.Snapshot, VirtualKey.Scroll, VirtualKey.Pause,
        ];

        // Navigation keys that some keyboards also use for numpad keys (the numpad key's Num Lock off function, such as numpad '.' reported as Delete)
        private static readonly VirtualKey[] NavKeysSharedWithNumpad =
        [
            VirtualKey.Insert, VirtualKey.Delete, VirtualKey.Home, VirtualKey.End, VirtualKey.PageUp, VirtualKey.PageDown,
            VirtualKey.Left, VirtualKey.Up, VirtualKey.Right, VirtualKey.Down,
        ];

        // Light indices of each group on a specific LampArray
        private sealed class LampGroups
        {
            public required string DeviceId;
            public required int LampCount;
            public required int[] AllIndices;
            public required int[] LeftSide;
            public required int[] Numpad;
            public required int[] NavCluster;
            public required int[] FullKeyboard;
            public required Dictionary<VK, int[]> LockKeys;

            public int[] ForScope(LockKeyLightingScope scope)
            {
                return scope switch
                {
                    LockKeyLightingScope.LeftSide => LeftSide,
                    LockKeyLightingScope.FullKeyboard => FullKeyboard,
                    LockKeyLightingScope.Numpad => Numpad,
                    LockKeyLightingScope.NavCluster => NavCluster,
                    _ => []
                };
            }
        }

        private static readonly System.Threading.Lock _groupsLock = new();
        private static LampGroups? _lampGroups;

        private static LampGroups GetLampGroups(LampArray lampArray)
        {
            lock (_groupsLock)
            {
                if (_lampGroups != null && _lampGroups.DeviceId == lampArray.DeviceId && _lampGroups.LampCount == lampArray.LampCount)
                    return _lampGroups;

                HashSet<int> leftSide = [];
                HashSet<int> numpad = [];
                HashSet<int> navCluster = [];

                foreach (VirtualKey vk in LeftSideKeys)
                    leftSide.UnionWith(lampArray.GetIndicesForKey(vk));
                foreach (VirtualKey vk in NumpadKeys)
                    numpad.UnionWith(lampArray.GetIndicesForKey(vk));
                foreach (VirtualKey vk in NavClusterKeys)
                    navCluster.UnionWith(lampArray.GetIndicesForKey(vk));

                // Numpad Enter always has the same key code as the main Enter key, and some keyboards report numpad keys with navigation key codes
                foreach (VirtualKey vk in NavKeysSharedWithNumpad)
                    SplitSharedKeyCode(lampArray, vk, numpadGroup: numpad, otherGroup: navCluster);
                SplitSharedKeyCode(lampArray, VirtualKey.Enter, numpadGroup: numpad, otherGroup: leftSide);

                Dictionary<VK, int[]> lockKeys = [];
                foreach (VK key in LayerOrder)
                    lockKeys[key] = lampArray.GetIndicesForKey((VirtualKey)key);

                // The full keyboard option covers every light except the Num Lock and Scroll Lock keys
                int[] allIndices = Enumerable.Range(0, lampArray.LampCount).ToArray();
                int[] fullKeyboard = allIndices.Except(lockKeys[VK.NumLock]).Except(lockKeys[VK.ScrollLock]).ToArray();

                _lampGroups = new LampGroups
                {
                    DeviceId = lampArray.DeviceId,
                    LampCount = lampArray.LampCount,
                    AllIndices = allIndices,
                    LeftSide = leftSide.ToArray(),
                    Numpad = numpad.ToArray(),
                    NavCluster = navCluster.ToArray(),
                    FullKeyboard = fullKeyboard,
                    LockKeys = lockKeys
                };
                return _lampGroups;
            }
        }

        // When a key code has more than one light, the rightmost light is the numpad key and the rest belong to the other group.
        // If the keyboard doesn't report light positions, the higher index is used instead, since numpad keys are usually listed later.
        private static void SplitSharedKeyCode(LampArray lampArray, VirtualKey vk, HashSet<int> numpadGroup, HashSet<int> otherGroup)
        {
            int[] indices = lampArray.GetIndicesForKey(vk);
            if (indices.Length == 0)
                return;

            int numpadIndex = -1;
            if (indices.Length > 1)
                numpadIndex = indices.OrderBy(i => lampArray.GetLampInfo(i).Position.X).ThenBy(i => i).Last();

            foreach (int index in indices)
            {
                if (index == numpadIndex)
                    numpadGroup.Add(index);
                else
                    otherGroup.Add(index);
            }
        }

        // Sets every light's color, layering each lock key's color over its group.
        // previewKey / previewColor are for when the user is picking a color for that key in the GUI.
        public static void SetLayeredColors_ToKeyboard(LampArray lampArray, Color standardColor, VK? previewKey = null, Color previewColor = default)
        {
            LampGroups groups = GetLampGroups(lampArray);

            Color[] colors = new Color[groups.LampCount];
            Array.Fill(colors, standardColor);

            foreach (VK key in LayerOrder)
            {
                if (MainWindow.CurrentConfig.GetMonitoredKey(key) is not MonitoredKey monitoredKey)
                    continue;

                (Color color, bool tiedToStandard) = GetStateColor(monitoredKey, standardColor);
                if (previewKey == key)
                {
                    color = previewColor;
                    tiedToStandard = false;
                }

                // A key whose current color is tied to the standard color only colors itself, so it doesn't cover other groups with the standard color
                LockKeyLightingScope scope = GetScope(key);
                int[] indices = (scope == LockKeyLightingScope.KeyOnly || tiedToStandard) ? groups.LockKeys[key] : groups.ForScope(scope);

                foreach (int index in indices)
                    colors[index] = color;
            }

            lampArray.SetColorsForIndices(colors, groups.AllIndices);
        }
    }
}
