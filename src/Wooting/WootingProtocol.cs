using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Dynamic_Lighting_Key_Indicator
{
    // Message framing, key positions and models for Wooting keyboards.
    // Follows the official Wooting RGB SDK (https://github.com/WootingKb/wooting-rgb-sdk, src/wooting-usb.c and src/wooting-rgb-sdk.c), which sends the same commands.
    // Command names in the comments are from libwootility (https://github.com/meeuw/libwootility).
    internal static class WootingProtocol
    {
        // Commands, sent as feature reports. None of them change or save the keyboard's profiles
        public const byte CommandSingleColor = 30; // WOOT_DEV_SINGLE_COLOR: Overrides one key's color
        public const byte CommandSingleReset = 31; // WOOT_DEV_RESET_COLOR: Returns one key to the profile's lighting
        public const byte CommandResetAll = 32;    // WOOT_DEV_RESET_ALL: Returns all keys to the profile's lighting
        public const byte CommandColorInit = 33;   // WOOT_DEV_INIT: Starts the SDK color mode

        // Report with a color for every matrix position (WootDevRawReport), sent as output report(s)
        private const byte ReportRawColors = 11;

        public const int MatrixRows = 6;
        public const int MatrixColumns = 21;

        // Builds a command's feature report. The parameters are placed in reverse order, as in the SDK's wooting_usb_send_feature_buff
        public static byte[] BuildCommand(WootingHidDevice device, byte command, byte p0 = 0, byte p1 = 0, byte p2 = 0, byte p3 = 0)
        {
            byte[] report = new byte[Math.Max(device.FeatureReportLength, 8)];
            report[0] = device.UsesD1DA ? (byte)1 : (byte)0;       // Report ID
            report[1] = device.UsesD1DA ? (byte)0xD1 : (byte)0xD0; // Magic word
            report[2] = 0xDA;
            report[3] = command;
            report[4] = p3;
            report[5] = p2;
            report[6] = p1;
            report[7] = p0;
            return report;
        }

        // Whether an input report is the keyboard's answer to a command: report ID, magic word, then the command it answers
        public static bool IsResponseTo(WootingHidDevice device, byte[] report, int length, byte command)
        {
            return length >= 4
                && report[1] == (device.UsesD1DA ? 0xD1 : 0xD0)
                && report[2] == 0xDA
                && report[3] == command;
        }

        // Builds the output report(s) for a full color frame. colors has one color per matrix position, row by row.
        // Returns null if the device's output reports are too small for it
        public static List<byte[]>? BuildColorFrame(WootingHidDevice device, Color[] colors)
        {
            // Message: magic word, report number, then each position's color as 16 bit RGB565, low byte first
            byte[] message = new byte[3 + (MatrixRows * MatrixColumns * 2)];
            message[0] = device.UsesD1DA ? (byte)0xD1 : (byte)0xD0;
            message[1] = 0xDA;
            message[2] = ReportRawColors;
            for (int i = 0; i < MatrixRows * MatrixColumns; i++)
            {
                ushort encoded = EncodeColor(colors[i]);
                message[3 + (i * 2)] = (byte)(encoded & 0xFF);
                message[4 + (i * 2)] = (byte)(encoded >> 8);
            }

            List<byte[]> reports = [];
            int outputLength = device.OutputReportLength;

            if (device.UsesD1DA)
            {
                // One numbered report, the smallest that fits (report 5 on current boards, which the SDK always uses).
                // Windows requires the buffer to be the size of the largest output report
                if (message.Length >= outputLength)
                    return null;

                byte reportId = 5;
                int smallestFit = int.MaxValue;
                foreach ((byte id, int size) in device.OutputReportSizes)
                {
                    if (id >= 2 && size >= message.Length && size < smallestFit)
                    {
                        reportId = id;
                        smallestFit = size;
                    }
                }

                byte[] report = new byte[outputLength];
                report[0] = reportId;
                Array.Copy(message, 0, report, 1, message.Length);
                reports.Add(report);
            }
            else
            {
                // A 256 byte message without report IDs, which boards that use small packets take in 64 byte pieces
                if (outputLength < 2)
                    return null;

                byte[] padded = new byte[256];
                Array.Copy(message, padded, message.Length);

                int pieceSize = outputLength - 1;
                for (int offset = 0; offset < padded.Length; offset += pieceSize)
                {
                    byte[] report = new byte[outputLength]; // Report ID 0
                    Array.Copy(padded, offset, report, 1, Math.Min(pieceSize, padded.Length - offset));
                    reports.Add(report);
                }
            }

            return reports;
        }

        private static ushort EncodeColor(Color color)
        {
            return (ushort)(((color.R & 0xF8) << 8) | ((color.G & 0xFC) << 3) | ((color.B & 0xF8) >> 3));
        }

        // ------------------------------------------ Key positions ------------------------------------------
        // Positions are (row, column) in the SDK's key matrix, see resources/keyboard-matrix-rows-columns.png in the SDK repository.
        // Commands take a position as one byte: column in the lower 5 bits, row in the upper 3 bits

        public static byte KeyId(int row, int column) => (byte)((row << 5) | column);

        public static readonly byte CapsLockKey = KeyId(3, 0);
        public static readonly byte NumLockKey = KeyId(1, 17);
        public static readonly byte ScrollLockKey = KeyId(0, 16);
        public static readonly byte ScrollLockKeySwapped = KeyId(0, 15); // Where Scroll Lock is when it's swapped with Pause in Wootility, like on a standard layout

        // Columns that have a key in each row of a full size board. ISO-only keys are included
        private static readonly int[][] KeyColumnsByRow =
        [
            [0, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20], // Esc, F1-F12, Print Screen, Pause, Scroll Lock, A1-A3, Mode
            [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20], // Number row, Insert, Home, Page Up, Num Lock, numpad / * -
            [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20], // Tab row, Delete, End, Page Down, numpad 7 8 9 +
            [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 17, 18, 19],                  // Caps Lock row, numpad 4 5 6
            [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 18, 19, 20],              // Shift row, Up, numpad 1 2 3 Enter
            [0, 1, 2, 6, 10, 11, 12, 13, 14, 15, 16, 18, 19],                            // Ctrl row, Left, Down, Right, numpad 0 .
        ];

        // Positions of the keys in a lock key's group that exist on a board with this many matrix columns.
        // scrollLockKey is the Scroll Lock key's position, which the full keyboard group leaves out
        public static List<byte> GetGroupKeys(LockKeyLightingScope scope, int boardColumns, byte scrollLockKey)
        {
            List<byte> keys = [];
            for (int row = 0; row < MatrixRows; row++)
            {
                foreach (int column in KeyColumnsByRow[row])
                {
                    if (column >= boardColumns)
                        continue;

                    byte key = KeyId(row, column);
                    bool inGroup = scope switch
                    {
                        LockKeyLightingScope.LeftSide => column <= 13,
                        LockKeyLightingScope.NavCluster => column >= 14 && column <= 16,
                        LockKeyLightingScope.Numpad => column >= 17 && row >= 1,
                        LockKeyLightingScope.FullKeyboard => key != NumLockKey && key != scrollLockKey,
                        _ => false
                    };

                    if (inGroup)
                        keys.Add(key);
                }
            }
            return keys;
        }

        // ------------------------------------------ Models ------------------------------------------

        // Model name and number of matrix columns, by product ID. Each model also has alternate product IDs that differ in the lowest bits
        public static (string Name, int Columns) GetModel(ushort productId)
        {
            return (productId & 0xFFF0) switch
            {
                0x1100 => ("Wooting One", 17),
                0x1200 => ("Wooting Two", 21),
                0x1210 => ("Wooting Two Lekker Edition", 21),
                0x1220 => ("Wooting Two HE", 21),
                0x1230 => ("Wooting Two HE (ARM)", 21),
                0x1300 => ("Wooting 60HE", 14),
                0x1310 => ("Wooting 60HE (ARM)", 14),
                0x1320 => ("Wooting 60HE+", 14),
                0x1340 => ("Wooting 60HE V2", 14),
                0x1400 => ("Wooting 80HE", 17),
                0x1500 => ("Wooting UwU", 7),
                0x1510 => ("Wooting UwU RGB", 7),
                _ => ("Wooting Keyboard", MatrixColumns)
            };
        }

        // Product ID from a HID interface path, such as \\?\HID#VID_31E3&PID_1230&MI_02&Col01#...
        public static ushort? GetProductId(string devicePath)
        {
            Match match = Regex.Match(devicePath, @"PID_([0-9A-Fa-f]{4})");
            if (match.Success && ushort.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort productId))
                return productId;
            return null;
        }

        public static string GetDisplayName(string devicePath)
        {
            ushort? productId = GetProductId(devicePath);
            return productId == null ? "Wooting Keyboard" : GetModel(productId.Value).Name;
        }

        // Whether a device ID is a Wooting configuration interface listed by WootingHidDevice.DeviceSelector
        public static bool IsWootingHidInterface(string deviceId)
        {
            return deviceId.Contains("VID_31E3", StringComparison.OrdinalIgnoreCase)
                && deviceId.Contains("{4D1E55B2-F16F-11CF-88CB-001111000030}", StringComparison.OrdinalIgnoreCase);
        }
    }
}
