using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Lyracord.Voice;

namespace Unicord.Universal.Models
{
    public class DeviceInformationWrapper
    {
        public DeviceInformation Info { get; set; }

        public string Id => Info?.Id;
        public string Name => Info?.Name;

        public static implicit operator DeviceInformationWrapper(DeviceInformation info) { return new DeviceInformationWrapper() { Info = info }; }
    }

    public class VoiceSettingsModel : ViewModelBase
    {
        private DeviceInformationWrapper _inputDevice;
        private DeviceInformationWrapper _outputDevice;

        public VoiceSettingsModel()
        {
            AvailableInputDevices = new List<DeviceInformationWrapper>();
            AvailableOutputDevices = new List<DeviceInformationWrapper>();
            AvailableInputDevices.Add(new DeviceInformationWrapper());
            AvailableOutputDevices.Add(new DeviceInformationWrapper());
        }

        public async Task LoadAsync()
        {
            foreach (var dev in await DeviceInformation.FindAllAsync(DeviceClass.AudioCapture))
            {
                AvailableInputDevices.Add(dev);
            }

            foreach (var dev in await DeviceInformation.FindAllAsync(DeviceClass.AudioRender))
            {
                AvailableOutputDevices.Add(dev);
            }

            var inputDeviceId = App.LocalSettings.Read<string>("InputDevice", null);
            var outputDeviceId = App.LocalSettings.Read<string>("OutputDevice", null);

            _inputDevice = AvailableInputDevices.FirstOrDefault(d => d?.Id == inputDeviceId);
            _outputDevice = AvailableOutputDevices.FirstOrDefault(d => d?.Id == outputDeviceId);

            InvokePropertyChanged(nameof(AvailableInputDevices));
            InvokePropertyChanged(nameof(AvailableOutputDevices));
            InvokePropertyChanged(nameof(InputDevice));
            InvokePropertyChanged(nameof(OutputDevice));
        }

        internal Task SaveAsync()
        {
            App.LocalSettings.Save("InputDevice", InputDevice?.Id);
            App.LocalSettings.Save("OutputDevice", OutputDevice?.Id);

            return Task.CompletedTask;
        }

        public List<DeviceInformationWrapper> AvailableInputDevices { get; set; }
        public List<DeviceInformationWrapper> AvailableOutputDevices { get; set; }

        public DeviceInformationWrapper InputDevice
        {
            get => _inputDevice;
            set => OnPropertySet(ref _inputDevice, value);
        }

        public DeviceInformationWrapper OutputDevice
        {
            get => _outputDevice;
            set => OnPropertySet(ref _outputDevice, value);
        }

        public uint SuppressionLevel
        {
            get => App.LocalSettings.Read("NoiseSuppression", (uint)NoiseSuppressionLevel.Medium);
            set => App.LocalSettings.Save("NoiseSuppression", value);
        }

        public bool VoiceActivity
        {
            get => App.LocalSettings.Read("VoiceActivity", true);
            set => App.LocalSettings.Save("VoiceActivity", value);
        }

        /// <summary>
        /// Windows 10 Mobile only: run voice inside a system VoIP call (call audio mode,
        /// loudspeaker routing). Exposed so it can be compared with plain in-app audio.
        /// </summary>
        public bool PhoneCallMode
        {
            get => App.LocalSettings.Read("PhoneCallMode", true);
            set
            {
                if (PhoneCallMode == value)
                    return;
                App.LocalSettings.Save("PhoneCallMode", value);
                InvokePropertyChanged(nameof(PhoneCallMode));
                _ = Voice.VoiceConnectionModel.ApplyPhoneCallModeSettingAsync(value);
            }
        }

        public bool EchoCancellation
        {
            get => App.LocalSettings.Read("EchoCancellation", true);
            set => App.LocalSettings.Save("EchoCancellation", value);
        }

        public bool AutomaticGainControl
        {
            get => App.LocalSettings.Read("AutomaticGainControl", true);
            set => App.LocalSettings.Save("AutomaticGainControl", value);
        }

        public int ScreenShareResolutionIndex
        {
            get => Voice.ScreenShareSettings.ResolutionIndex;
            set
            {
                if (value < 0 || value >= Voice.ScreenShareSettings.ResolutionOptions.Length)
                    return;
                Voice.ScreenShareSettings.ResolutionIndex = value;
                InvokePropertyChanged(nameof(ScreenShareResolutionIndex));
            }
        }

        public int ScreenShareFpsIndex
        {
            get => Voice.ScreenShareSettings.FpsIndex;
            set
            {
                if (value < 0 || value >= Voice.ScreenShareSettings.FpsOptions.Length)
                    return;
                Voice.ScreenShareSettings.FpsIndex = value;
                InvokePropertyChanged(nameof(ScreenShareFpsIndex));
            }
        }

        public int ScreenShareBitrateIndex
        {
            get => Voice.ScreenShareSettings.BitrateIndex;
            set
            {
                if (value < 0 || value >= Voice.ScreenShareSettings.BitrateKbpsOptions.Length)
                    return;
                Voice.ScreenShareSettings.BitrateIndex = value;
                InvokePropertyChanged(nameof(ScreenShareBitrateIndex));
            }
        }
    }
}
