using Microsoft.UI.Xaml;
using System;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;

namespace Dynamic_Lighting_Key_Indicator
{
    // Device handling for when the Wooting API is selected. Wooting keyboards are listed by the same device watcher as LampArrays, using WootingHidDevice.DeviceSelector
    public sealed partial class MainWindow : Window
    {
        private async Task<LampArrayInfo?> AttachToWootingDevice_Async(DeviceInformation device)
        {
            // Clear anything that depends on a previous Dynamic Lighting device
            ColorSetter.DefineCurrentDevice(null);

            string displayName = WootingProtocol.GetDisplayName(device.Id);
            bool attached = await WootingController.AttachAsync(device.Id);

            if (!attached)
            {
                Logging.WriteDebug("Failed to open the Wooting keyboard: " + device.Id);

                // Update on UI thread
                DispatcherQueue.TryEnqueue(() =>
                {
                    ViewModel.DeviceStatusMessage = new DeviceStatusInfo(DeviceStatusInfo.Msg.ErrorInitializing, suffix: displayName);
                });
                return null;
            }

            Logging.WriteDebug("   > Successfully attached to Wooting keyboard");
            deviceWasConnected = true;

            LampArrayInfo info = new LampArrayInfo(device.Id, displayName, lampArray: null);
            AttachedDevice = info;

            // Set user config device ID
            currentConfig.DeviceId = device.Id;

            ViewModel.CheckIfApplyButtonShouldBeEnabled();

            // Initialize the keyboard hook and callback to monitor key states
            IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            KeyStatesHandler.InitializeRawInput(hwnd, currentConfig.DirectDetectionEnabled);

            return info;
        }

        // Saves the attached Wooting keyboard as the device to reconnect to, and draws the current colors on it
        private static async void ApplyLightingToWootingDevice_AndSaveIdToConfig(LampArrayInfo deviceInfo)
        {
            currentConfig.DeviceId = deviceInfo.id;

            if (configSavedOnDisk.DeviceId != currentConfig.DeviceId)
            {
                await UserConfig.UpdateConfigFile_SpecificSetting_Async(
                    setting: UserConfig.StandaloneSettings.DeviceId,
                    configSavedOnDisk: configSavedOnDisk,
                    currentConfig: currentConfig,
                    value: deviceInfo.id
                );
            }

            WootingController.Refresh();
        }

        // Called when the lighting API dropdown changes. The listed devices and the attached device belong to the previous API,
        // so the device watcher is stopped, the same as clicking Disable. Clicking Enable then lists the devices of the new API
        internal void OnLightingApiChanged()
        {
            if (!ViewModel.IsWatcherRunning)
                return;

            AttachedDevice = null;
            availableDevices.Clear();
            StopWatchingForLampArrays();
        }
    }
}
