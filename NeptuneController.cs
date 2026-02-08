using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using hidapi;
using neptune_hidapi.net.Hid;
using neptune_hidapi.net.Util;

namespace neptune_hidapi.net
{
    public class NeptuneController
    {
        private HidDevice _hidDevice;
        private ushort _vid = 0x28de,
            _pid = 0x1205;
        private Task _configureTask;
        private bool _active = false;

        public bool LizardMouseEnabled { get; set; }
        public bool LizardButtonsEnabled { get; set; }
        public string SerialNumber { get; private set; }
        public Func<NeptuneControllerInputEventArgs, Task> OnControllerInputReceived;

        public NeptuneController()
        {
            _hidDevice = new HidDevice(_vid, _pid, 64);
            _hidDevice.OnInputReceived = input => Task.Run(() => OnInputReceived(input));
        }

        private void OnInputReceived(HidDeviceInputReceivedEventArgs e)
        {
            if (e.Buffer[0] == 1)
            {
                SDCInput input = e.Buffer.ToStructure<SDCInput>();
                NeptuneControllerInputState state = new NeptuneControllerInputState(input);
                if (OnControllerInputReceived != null)
                    OnControllerInputReceived(new NeptuneControllerInputEventArgs(state));
            }
            else { }
        }

        private double MapValue(double a, double b, double c) => a / b * c;

        public async Task<bool> SetHaptic(
            byte position,
            ushort amplitude,
            ushort period,
            ushort count
        )
        {
            SDCHapticPacket haptic = new SDCHapticPacket();

            haptic.packet_type = 0x8f;
            haptic.len = 0x07;
            haptic.position = position;
            haptic.amplitude = amplitude;
            haptic.period = period;
            haptic.count = count;

            byte[] data = GetHapticDataBytes(haptic);

            await _hidDevice.RequestFeatureReportAsync(data);

            return true;
        }

        private byte[] GetHapticDataBytes(SDCHapticPacket packet)
        {
            int size = Marshal.SizeOf(packet);
            byte[] arr = new byte[size];
            IntPtr ptr = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(packet, ptr, false);
            Marshal.Copy(ptr, arr, 0, size);
            Marshal.FreeHGlobal(ptr);
            return arr;
        }

        private async Task<bool> SetLizardMode(bool mouse, bool buttons)
        {
            // Reference: Linux kernel hid-steam.c, SDL SDL_hidapi_steamdeck.c
            //
            // Key commands:
            // - 0x80 SET_DIGITAL_MAPPINGS: Add button→key mappings (doesn't clear existing)
            // - 0x81 CLEAR_DIGITAL_MAPPINGS: Clear all mappings (disrupts mouse/trackpad!)
            // - 0x85 SET_DEFAULT_DIGITAL_MAPPINGS: Restore default button mappings
            // - 0x87 SET_SETTINGS_VALUES: Set individual settings
            // - 0x8E LOAD_DEFAULT_SETTINGS: Restore all settings to firmware defaults
            //
            // To disable buttons while keeping mouse working, we use 0x80 to remap all
            // buttons to KEY_NONE (avoiding 0x81 which disrupts trackpad mouse state).
            // Trigger mouse clicks (L2→right-click) are disabled via TRIGGER_MODE setting.

            try
            {
                if (mouse && buttons)
                {
                    // Both on: restore everything to firmware defaults.
                    await _hidDevice.RequestFeatureReportAsync(new byte[] { 0x85, 0x00 });
                    await _hidDevice.RequestFeatureReportAsync(new byte[] { 0x8e, 0x00 });
                }
                else if (mouse && !buttons)
                {
                    // Mouse on, buttons off.
                    // Use 0x80 to remap all buttons to KEY_NONE (avoids 0x81 which disrupts mouse).
                    byte[] mapButtonsToNone = new byte[]
                    {
                        0x80,
                        0x0a, // ID_SET_DIGITAL_MAPPINGS, length=10
                        0xff,
                        0xff,
                        0xff,
                        0xff, // button_mask low (all buttons)
                        0xff,
                        0xff,
                        0xff,
                        0xff, // button_mask high
                        0x00,
                        0x00, // DEVICE_KEYBOARD, KEY_NONE
                    };
                    await _hidDevice.RequestFeatureReportAsync(mapButtonsToNone);

                    // Disable trigger mouse clicks (L2→right-click) and watchdog.
                    byte[] settings = new byte[]
                    {
                        0x87,
                        0x09, // ID_SET_SETTINGS_VALUES, length=9
                        0x3e,
                        0x00,
                        0x00, // TRIGGER_MODE = 0
                        0x44,
                        0x64,
                        0x00, // TRIGGER_THRESHOLD_PERCENT = 100
                        0x47,
                        0x00,
                        0x00, // STEAM_WATCHDOG_ENABLE = 0
                    };
                    await _hidDevice.RequestFeatureReportAsync(settings);
                }
                else
                {
                    // Mouse off (buttons on or off).
                    // Use 0x81 to clear all mappings, then restore button mappings if needed.
                    await _hidDevice.RequestFeatureReportAsync(new byte[] { 0x81, 0x00 });

                    if (buttons)
                    {
                        await _hidDevice.RequestFeatureReportAsync(new byte[] { 0x85, 0x00 });
                    }

                    // Disable trackpad mouse, trigger mouse clicks, and watchdog.
                    byte[] settings = new byte[]
                    {
                        0x87,
                        0x18, // ID_SET_SETTINGS_VALUES, length=24
                        0x07,
                        0x07,
                        0x00, // LEFT_TRACKPAD_MODE = NONE
                        0x08,
                        0x07,
                        0x00, // RIGHT_TRACKPAD_MODE = NONE
                        0x18,
                        0x00,
                        0x00, // SMOOTH_ABSOLUTE_MOUSE = 0
                        0x34,
                        0xff,
                        0xff, // LEFT_TRACKPAD_CLICK_PRESSURE = 0xFFFF
                        0x35,
                        0xff,
                        0xff, // RIGHT_TRACKPAD_CLICK_PRESSURE = 0xFFFF
                        0x3e,
                        0x00,
                        0x00, // TRIGGER_MODE = 0
                        0x44,
                        0x64,
                        0x00, // TRIGGER_THRESHOLD_PERCENT = 100
                        0x47,
                        0x00,
                        0x00, // STEAM_WATCHDOG_ENABLE = 0
                    };
                    await _hidDevice.RequestFeatureReportAsync(settings);
                }
            }
            catch
            {
                return false;
            }
            return true;
        }

        private async Task ConfigureLoop()
        {
            while (_active)
            {
                await SetLizardMode(LizardMouseEnabled, LizardButtonsEnabled);
                await Task.Delay(250);
            }
        }

        public async Task<string> ReadSerialNumberAsync()
        {
            byte[] request = new byte[] { 0xAE, 0x15, 0x01 };
            byte[] response = await _hidDevice.RequestFeatureReportAsync(request);
            byte[] serial = new byte[response.Length - 5];
            Array.Copy(response, 4, serial, 0, serial.Length);

            return Encoding.ASCII.GetString(serial).TrimEnd((Char)0);
        }
        public string ReadSerialNumber()
        {
            byte[] request = new byte[] { 0xAE, 0x15, 0x01 };
            byte[] response = _hidDevice.RequestFeatureReport(request);
            byte[] serial = new byte[response.Length - 5];
            Array.Copy(response, 4, serial, 0, serial.Length);

            return Encoding.ASCII.GetString(serial).TrimEnd((Char)0);
        }

        public async Task OpenAsync()
        {
            if (!await _hidDevice.OpenDeviceAsync())
                throw new Exception("Could not open device!");
            SerialNumber = await ReadSerialNumberAsync();
            _hidDevice.BeginRead();
            _active = true;
            _configureTask = ConfigureLoop();
        }
        public void Open()
        {
            if (!_hidDevice.OpenDevice())
                throw new Exception("Could not open device!");
            SerialNumber = ReadSerialNumber();
            _hidDevice.BeginRead();
            _active = true;
            _configureTask = ConfigureLoop();
        }

        public Task CloseAsync() => Task.Run(() => Close());
        public void Close()
        {
            if (_hidDevice.IsDeviceValid)
                _hidDevice.EndRead();
            _hidDevice.Dispose();
            _active = false;
        }
    }
}
