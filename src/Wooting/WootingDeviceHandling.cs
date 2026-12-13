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
        // so a running device watcher is restarted to list the devices of the new API. The new watcher is started once the old one
        // has stopped, because the old one's Stopped event detaches whatever device is attached
        internal void OnLightingApiChanged()
        {
            // The color buttons show the default color differently with the Wooting API
            ForceUpdateButtonBackgrounds();
            ForceUpdateAllButtonGlyphs();

            if (!ViewModel.IsWatcherRunning || m_deviceWatcher == null)
                return;

            m_deviceWatcher.Stopped += (sender, args) => DispatcherQueue.TryEnqueue(() =>
            {
                // Unless it was started again in the meantime with the Enable button
                if (!ViewModel.IsWatcherRunning)
                    StartWatchingForLampArrays();
            });

            AttachedDevice = null;
            availableDevices.Clear();
            StopWatchingForLampArrays();
        }

        // With the Wooting API, a keyboard that is the only one listed gets selected in the device dropdown, so it can be applied right away
        private void SelectOnlyWootingDeviceIfNoneSelected()
        {
            if (currentConfig.LightingApi != LightingApi.Wooting || availableDevices.Count != 1 || dropdownDevices.SelectedIndex != -1)
                return;

            dropdownDevices.SelectedIndex = 0; // Its SelectionChanged handler updates the Apply button
        }
    }
}
