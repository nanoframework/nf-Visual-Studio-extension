//
// Copyright (c) .NET Foundation and Contributors
// See LICENSE file in the project root for full license information.
//

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.VisualStudio.Shell;
using nanoFramework.Tools.Debugger;
using nanoFramework.Tools.Debugger.Extensions;
using nanoFramework.Tools.Debugger.NFDevice;
using nanoFramework.Tools.Debugger.WireProtocol;
using nanoFramework.Tools.VisualStudio.Extension.ToolWindow.ViewModel;
using static nanoFramework.Tools.VisualStudio.Extension.ToolWindow.ViewModel.DeviceExplorerViewModel.Messages;
using Task = System.Threading.Tasks.Task;

namespace nanoFramework.Tools.VisualStudio.Extension
{
    /// <summary>
    /// The Device Explorer operations on the selected device, and the rules that enable them.
    /// </summary>
    /// <remarks>
    /// This class doesn't depend on any UI: progress and results are reported through <see cref="MessageCentre"/>,
    /// the changes to the enable rules through the <see cref="StateChanged"/> event.
    /// The device state is owned by <see cref="NanoFrameworkPackage.DeviceExplorerViewModel"/>.
    /// </remarks>
    internal static class DeviceOperations
    {
        // Timeout for exclusive access
        private const int ExclusiveAccessTimeout = 3000;
        private static readonly object s_messageRecipient = new object();

        private static INanoDeviceCommService s_nanoDeviceCommService;

        private static IVirtualDeviceService s_virtualDeviceService;

        // the virtual device is started and stopped one operation at a time
        private static readonly SemaphoreSlim s_virtualDeviceLock = new SemaphoreSlim(1, 1);

        private static int s_runningVirtualDeviceOperations;

        // set while a virtual device that failed to start is disabled again
        [ThreadStatic]
        private static bool s_revertingVirtualDeviceEnabled;

        private static int s_runningOperations;

        private static string s_operationText;

        private static bool s_isEnumerating;

        // what was read from each device, so it's read only once
        private static readonly Dictionary<NanoDeviceBase, DeviceCapabilitiesData> s_capabilitiesCache = new Dictionary<NanoDeviceBase, DeviceCapabilitiesData>();

        /// <summary>
        /// Raised when the state used by the enable rules has changed: devices, selection, running operations, enumeration or options.
        /// </summary>
        /// <remarks>Can be raised on any thread.</remarks>
        public static event EventHandler StateChanged;


        private static DeviceExplorerViewModel ViewModel => NanoFrameworkPackage.DeviceExplorerViewModel;

        /// <summary>
        /// Text describing the operation that is running, <see langword="null"/> if there is none.
        /// </summary>
        public static string OperationText => Volatile.Read(ref s_operationText);

        /// <summary>
        /// <see langword="true"/> while an operation on the selected device is running.
        /// </summary>
        public static bool IsBusy => Volatile.Read(ref s_runningOperations) > 0;

        /// <summary>
        /// <see langword="true"/> while the device watchers are looking for devices.
        /// </summary>
        public static bool IsEnumerating => Volatile.Read(ref s_isEnumerating);

        /// <summary>
        /// Sets up the device communication service and the listeners for the Device Explorer view model.
        /// </summary>
        /// <param name="package">Owner package, not null.</param>
        public static async Task InitializeAsync(AsyncPackage package)
        {
            object nanoDeviceCommService = await package.GetServiceAsync(typeof(NanoDeviceCommService));
            Microsoft.Assumes.Present(nanoDeviceCommService);

            s_nanoDeviceCommService = nanoDeviceCommService as INanoDeviceCommService;

            // setup message listeners to be notified of events occurring in the View Model
            // before the watchers are started, so the first messages aren't missed
            WeakReferenceMessenger.Default.Register<SelectedNanoDeviceHasChangedMessage>(s_messageRecipient, static (r, message) => OnSelectedDeviceChanged());
            WeakReferenceMessenger.Default.Register<NanoDevicesCollectionHasChangedMessage>(s_messageRecipient, static (r, message) => RaiseStateChanged());
            WeakReferenceMessenger.Default.Register<NanoDeviceEnumerationCompletedMessage>(s_messageRecipient, static (r, message) => OnDeviceEnumerationCompleted());

            // this starts the device watchers
            ViewModel.NanoDeviceCommService = s_nanoDeviceCommService;

            s_isEnumerating = !NanoSettings.DeviceWatchersDisabled
                && !s_nanoDeviceCommService.DebugClient.IsDevicesEnumerationComplete;

            s_virtualDeviceService = await package.GetServiceAsync(typeof(VirtualDeviceService)) as IVirtualDeviceService;

            if (s_virtualDeviceService != null)
            {
                s_virtualDeviceService.StateChanged += static (sender, e) => RaiseStateChanged();
            }

            // the virtual device follows its setting, changed from Device Explorer or from the options page
            NanoSettings.SettingChanged += OnSettingChanged;
        }

        #region enable rules

        /// <summary>
        /// A device is present and selected, and no other operation is running.
        /// </summary>
        public static bool CanRunDeviceOperation =>
            !IsBusy
            && ViewModel?.SelectedDevice != null
            && !IsLocked(ViewModel.SelectedDevice)
            && ViewModel.AvailableDevicesSnapshot.Count > 0;

        /// <summary>
        /// Checks if the selected device can be rebooted with <paramref name="rebootOption"/>.
        /// </summary>
        /// <param name="rebootOption">The reboot option. <see langword="null"/> is the default reboot, chosen after connecting to the device.</param>
        public static bool CanReboot(RebootOptions? rebootOption)
        {
            if (!CanRunDeviceOperation)
            {
                return false;
            }

            NanoDeviceBase device = ViewModel.SelectedDevice;

            if (device.IsMcubootSmp)
            {
                // the SMP client only does a normal reboot
                return rebootOption is null or RebootOptions.NormalReboot;
            }

            return rebootOption switch
            {
                // the booters don't have a network connection
                RebootOptions.EnterNanoBooter when IsNetworkDevice(device) => false,
                RebootOptions.EnterProprietaryBooter when IsNetworkDevice(device) => false,
                RebootOptions.EnterMcubootSerial when IsNetworkDevice(device) => false,

                // MCUboot serial recovery (SMP), if the target has MCUboot
                RebootOptions.EnterMcubootSerial => device.HasMCUboot,

                // reboot nanoBooter, if available on target
                RebootOptions.EnterNanoBooter => device.HasNanoBooter,

                // reboot to bootloader, if available on target
                RebootOptions.EnterProprietaryBooter => device.HasProprietaryBooter,

                // reboot CLR if we are on CLR
                RebootOptions.ClrOnly => device.DebugEngine?.IsConnectedTonanoCLR ?? false,

                _ => true,
            };
        }

        /// <summary>
        /// Devices can be rescanned when the watchers are enabled and not already looking for devices.
        /// </summary>
        public static bool CanRescan => !NanoSettings.DeviceWatchersDisabled && !IsEnumerating;

        /// <summary>
        /// <see langword="true"/> while the virtual device is being set up, started or stopped, here or when Visual Studio starts.
        /// </summary>
        public static bool IsVirtualDeviceBusy =>
            Volatile.Read(ref s_runningVirtualDeviceOperations) > 0
            || (s_virtualDeviceService?.IsOperationRunning ?? false);

        /// <summary>
        /// The virtual device is running.
        /// </summary>
        public static bool IsVirtualDeviceRunning => s_virtualDeviceService?.VirtualDeviceIsRunning ?? false;

        /// <summary>
        /// The virtual device can be enabled or disabled: nothing is being done to it.
        /// </summary>
        public static bool CanToggleVirtualDevice =>
            s_virtualDeviceService != null
            && s_virtualDeviceService.CanStartStopVirtualDevice
            && !IsVirtualDeviceBusy;

        /// <summary>
        /// The virtual device can be restarted, or its nanoCLR updated: it's enabled and nothing is being done to it.
        /// </summary>
        public static bool CanRunVirtualDeviceOperation => CanToggleVirtualDevice && NanoSettings.VirtualDeviceEnabled;

        #endregion

        #region device operations

        /// <summary>
        /// Pings the selected device.
        /// </summary>
        public static Task PingAsync()
        {
            return RunDeviceOperationAsync(
                "deviceexplorer.ping",
                "Pinging {0}...",
                connect: true,
                (device, description, telemetry) =>
                {
                    // ping device
                    var reply = device.Ping();

                    telemetry
                        .SetProperty("ping_result", reply)
                        .Complete(reply == ConnectionSource.Unknown ? "NoReply" : TelemetryOperation.ResultOk);

                    if (reply == ConnectionSource.nanoBooter)
                    {
                        Report($"{description} is active running nanoBooter.");
                    }
                    else if (reply == ConnectionSource.nanoCLR)
                    {
                        Report($"{description} is active running nanoCLR.");
                    }
                    else
                    {
                        Report($"No reply from {description}", isWarning: true);
                    }

                    return Task.CompletedTask;
                });
        }

        /// <summary>
        /// Reads the capabilities of the selected device, stores them in the view model and outputs them.
        /// </summary>
        public static Task QueryCapabilitiesAsync()
        {
            var deviceExplorer = ViewModel;

            return RunDeviceOperationAsync(
                "deviceexplorer.capabilities",
                "Querying {0} capabilities...",
                connect: false,
                (device, description, telemetry) =>
                {
                    if (!ConnectAndReadCapabilities(device, deviceExplorer))
                    {
                        Report($"Error retrieving device information from {description}. Please reconnect device.", isWarning: true);

                        telemetry.Complete("DeviceInfoFailed");

                        return Task.CompletedTask;
                    }

                    telemetry
                        .SetProperty("connection_source", deviceExplorer.LastDeviceConnectionSource)
                        .Complete(TelemetryOperation.ResultOk);

                    OutputCapabilities(deviceExplorer);

                    Report($"{description} capabilities are in the Output window.");

                    return Task.CompletedTask;
                });
        }

        /// <summary>
        /// Reads the capabilities of the selected device, unless they were already read. Nothing is reported, this only fills the cache.
        /// </summary>
        public static Task ReadCapabilitiesIfNeededAsync()
        {
            var deviceExplorer = ViewModel;
            var selected = deviceExplorer?.SelectedDevice;

            if (selected is null || selected.IsMcubootSmp || GetCachedCapabilitiesData(selected) != null)
            {
                return Task.CompletedTask;
            }

            return RunDeviceOperationAsync(
                "deviceexplorer.readdetails",
                "Reading {0} details...",
                connect: false,
                (device, description, telemetry) =>
                {
                    bool read = ConnectAndReadCapabilities(device, deviceExplorer);

                    telemetry.Complete(read ? TelemetryOperation.ResultOk : "DeviceInfoFailed");

                    return Task.CompletedTask;
                },
                quiet: true);
        }

        /// <summary>
        /// Forgets what was read from the devices, after it was changed: deployment, firmware update, erase or reboot.
        /// </summary>
        /// <param name="device">The device that was changed, <see langword="null"/> for all devices.</param>
        public static void InvalidateCapabilities(NanoDeviceBase device = null)
        {
            lock (s_capabilitiesCache)
            {
                if (device is null)
                {
                    s_capabilitiesCache.Clear();
                }
                else
                {
                    s_capabilitiesCache.Remove(device);
                }
            }
        }

        /// <summary>
        /// Erases the deployment area of the selected device.
        /// </summary>
        public static Task EraseDeploymentAsync()
        {
            var deviceExplorer = ViewModel;

            var logProgressIndicator = new Progress<string>(MessageCentre.InternalErrorWriteLine);
            var progressIndicator = new Progress<MessageWithProgress>((m) => MessageCentre.StartMessageWithProgress(m));

            return RunDeviceOperationAsync(
                "deviceexplorer.erase",
                "Erasing {0} deployment area...",
                connect: false,
                (device, description, telemetry) =>
                {
                    // connect to the device
                    if (!NetworkDeviceAuthentication.Run(device, () => device.DebugEngine.Connect(false, true)))
                    {
                        // reset property to force that device capabilities are retrieved on next connection
                        deviceExplorer.LastDeviceConnectedHash = 0;

                        ReportNotResponding(description, telemetry);

                        return Task.CompletedTask;
                    }

                    try
                    {
                        // the erase can change the device even if it fails half way: what was read from it isn't valid anymore
                        deviceExplorer.LastDeviceConnectedHash = 0;
                        InvalidateCapabilities(device);

                        bool erased = device.HasMCUboot
                            ? EraseMcubootDeploymentSlots(device, description)
                            : device.Erase(
                                EraseOptions.Deployment,
                                progressIndicator,
                                logProgressIndicator);

                        if (erased)
                        {
                            Report($"{description} deployment area erased.");

                            telemetry.Complete(TelemetryOperation.ResultOk);
                        }
                        else
                        {
                            // report issue to user
                            Report($"Error erasing {description} deployment area.", isWarning: true);

                            telemetry.Complete(TelemetryOperation.ResultFailed);
                        }
                    }
                    catch (Exception ex)
                    {
                        telemetry.Fail(ex, "deviceexplorer.erase");

                        // report issue to user
                        Report($"Error erasing {description} deployment area.", isWarning: true);
                    }

                    return Task.CompletedTask;
                });
        }

        private const uint McubootDeploymentImageIndex = 1;

        private static bool EraseMcubootDeploymentSlots(NanoDeviceBase device, string description)
        {
            bool success = true;

            // the firmware doesn't stop the CLR while erasing: pause it so it doesn't run over erased flash
            bool clrRunning = device.DebugEngine.IsConnectedTonanoCLR;

            if (clrRunning && !device.DebugEngine.PauseExecution())
            {
                // erasing under a running CLR crashes it
                Report($"Couldn't pause the execution on {description}, the deployment slots weren't erased.", isWarning: true);

                return false;
            }

            try
            {
                success = EraseMcubootSlots(device, description);
            }
            finally
            {
                // restart the CLR, the device re-enumerates after this
                if (clrRunning && !device.RebootDevice(RebootOptions.ClrOnly))
                {
                    // the slots are erased, only the restart failed
                    Report($"Couldn't restart the CLR on {description}, reboot the device.", isWarning: true);
                }
            }

            return success;
        }

        private static bool EraseMcubootSlots(NanoDeviceBase device, string description)
        {
            bool success = true;

            foreach (var slot in new[] { MonitorImageSlot.Secondary, MonitorImageSlot.Primary })
            {
                var (errorCode, erased) = device.DebugEngine.EraseImage(McubootDeploymentImageIndex, (uint)slot);

                if (!erased)
                {
                    string reason = errorCode switch
                    {
                        MonitorImageErrorCode.NoReply => "the device didn't reply",
                        MonitorImageErrorCode.NotAcknowledged => "the device didn't acknowledge the request",
                        MonitorImageErrorCode.BadArgument => "the device doesn't have this slot",
                        MonitorImageErrorCode.FlashOpen => "the flash area couldn't be opened",
                        MonitorImageErrorCode.Erase => "the flash erase failed",
                        MonitorImageErrorCode.Busy => "the device is busy",
                        _ => errorCode.ToString(),
                    };

                    Report($"Error erasing the {slot.ToString().ToLowerInvariant()} deployment slot of {description}: {reason}.", isWarning: true);

                    success = false;
                }
            }

            return success;
        }

        /// <summary>
        /// Reboots the selected device.
        /// </summary>
        /// <param name="rebootOption">The reboot option. <see langword="null"/> reboots the CLR when the device is running it, otherwise does a normal reboot.</param>
        public static Task RebootAsync(RebootOptions? rebootOption)
        {
            var deviceExplorer = ViewModel;

            return RunDeviceOperationAsync(
                "deviceexplorer.reboot",
                "Rebooting {0}...",
                connect: false,
                (device, description, telemetry) =>
                {
                    // a device running the MCUboot SMP client doesn't speak Wire Protocol: no connection, and it only reboots normally
                    bool isSmp = device.IsMcubootSmp;

                    // connect to the device
                    if (!isSmp && !NetworkDeviceAuthentication.Run(device, () => device.DebugEngine.Connect(false, true)))
                    {
                        // reset property to force that device capabilities are retrieved on next connection
                        deviceExplorer.LastDeviceConnectedHash = 0;

                        ReportNotResponding(description, telemetry);

                        return Task.CompletedTask;
                    }

                    try
                    {
                        // reset the hash for the connected device so the deployment information can be refreshed, if and when requested
                        deviceExplorer.LastDeviceConnectedHash = 0;

                        // what's running on the device changes
                        InvalidateCapabilities(device);

                        // the default reboot option is the expected one for the current state of the device
                        var option = rebootOption
                            ?? (!isSmp && device.DebugEngine.IsConnectedTonanoCLR ? RebootOptions.ClrOnly : RebootOptions.NormalReboot);

                        MessageCentre.OutputMessage($"Sending reboot command to {description}.");

                        var rebootLog = new Progress<string>(MessageCentre.InternalErrorWriteLine);

                        bool rebooted = device.RebootDevice(option, rebootLog);

                        if (isSmp)
                        {
                            if (!rebooted)
                            {
                                telemetry.Complete(TelemetryOperation.ResultFailed);

                                Report($"Error sending reboot command to {description}.", isWarning: true);

                                return Task.CompletedTask;
                            }

                            // it boots the firmware, it will show up as a different device, some need a rescan for that
                            Report($"{description} is rebooting. Rescan the devices if it doesn't show up again.");
                        }

                        if (option == RebootOptions.EnterMcubootSerial)
                        {
                            if (!rebooted)
                            {
                                telemetry.Complete(TelemetryOperation.ResultFailed);

                                Report($"{description} didn't enter MCUboot serial recovery. The target needs MCUboot and support to soft reboot.", isWarning: true);

                                return Task.CompletedTask;
                            }

                            // it will show up again as an MCUboot SMP device, some need a rescan for that
                            Report($"{description} is rebooting into MCUboot serial recovery. It will show up as an MCUboot device, rescan the devices if it doesn't.");
                        }

                        telemetry
                            .SetProperty("reboot_type", option)
                            .Complete(TelemetryOperation.ResultOk);

                    }
                    catch (Exception ex)
                    {
                        telemetry.Fail(ex, "deviceexplorer.reboot");

                        // report issue to user
                        Report($"Error sending reboot command to {description}.", isWarning: true);
                    }

                    return Task.CompletedTask;
                });
        }

        /// <summary>
        /// Reads the network configuration of the selected device and calls <paramref name="editConfiguration"/> with it,
        /// while the device is still connected, so the configuration can be edited and applied.
        /// </summary>
        /// <param name="editConfiguration">Shows the editor for the network configuration, and completes when it's closed.</param>
        public static Task EditNetworkConfigurationAsync(Func<NetworkConfigurationViewModel, Task> editConfiguration)
        {
            return RunDeviceOperationAsync(
                "deviceexplorer.networkconfig",
                "Reading {0} network configuration...",
                connect: false,
                async (device, description, telemetry) =>
                {
                    // connect to the device
                    if (!NetworkDeviceAuthentication.Run(device, () => device.DebugEngine.Connect(false, true)))
                    {
                        ReportNotResponding(description, telemetry);

                        return;
                    }

                    NetworkConfigurationViewModel configuration;

                    try
                    {
                        // the device does every change to its configuration storage: older firmware can't be configured
                        var storageInfo = device.DebugEngine.GetConfigurationStorageInfo();

                        if (storageInfo is null)
                        {
                            Report($"The firmware of {description} can't change its network configuration. Update the firmware of the device.", isWarning: true);

                            telemetry.Complete("FirmwareUpdateRequired", true);

                            // done here
                            return;
                        }

                        // the 1st network interface, if exists
                        var networkConfigurations = device.DebugEngine.GetAllNetworkConfigurations();

                        // all the Wi-Fi profiles, in slot order
                        var wirelessConfigurations = device.DebugEngine.GetAllWireless80211Configurations();

                        if (networkConfigurations.Count == 0
                           && wirelessConfigurations.Count == 0)
                        {
                            // no network configuration available: device doesn't have network capabilities
                            Report($"{description} doesn't have network capabilities. Can't open Network Configuration dialog.", isWarning: true);

                            telemetry.Complete("NoNetworkCapabilities", true);

                            // done here
                            return;
                        }

                        configuration = new NetworkConfigurationViewModel(
                            device,
                            networkConfigurations.Count > 0
                                ? networkConfigurations[0]
                                : new DeviceConfiguration.NetworkConfigurationProperties(),
                            wirelessConfigurations,
                            storageInfo,
                            device.DebugEngine.Capabilities?.CanChangeMacAddress ?? false);

                        telemetry
                            .SetProperty("wireless", wirelessConfigurations.Count > 0)
                            .SetProperty("wifi_profiles", wirelessConfigurations.Count);
                    }
                    catch (Exception ex)
                    {
                        telemetry.Fail(ex, "deviceexplorer.networkconfig");

                        // report issue to user
                        Report($"Error reading {description} configurations.", isWarning: true);

                        return;
                    }

                    // the operation still runs while the user is editing, to keep the device connected
                    MessageCentre.UpdateProgressMessage($"Editing the network configuration of {description}...");
                    SetOperationText(null);

                    await editConfiguration(configuration);

                    telemetry.Complete(TelemetryOperation.ResultOk);
                });
        }

        /// <summary>
        /// Writes what was changed in the network configuration dialog to its device, with the configuration storage operations
        /// of the device: the Wi-Fi profiles that were deleted, the network interface, the Wi-Fi profiles that were edited (each
        /// one in its slot), the ones that were added and the certificates.
        /// Has to be called from the editor shown by <see cref="EditNetworkConfigurationAsync"/>, while the device is connected,
        /// and away from the UI thread.
        /// </summary>
        /// <param name="configuration">The network configuration being edited. What's written is marked as saved.</param>
        /// <returns><see langword="null"/> if everything was written, otherwise what failed. The rest can be written again.</returns>
        public static string ApplyNetworkConfiguration(NetworkConfigurationViewModel configuration)
        {
            ThreadHelper.ThrowIfOnUIThread();

            var device = configuration.Device;
            var description = configuration.DeviceDescription;

            // check if debugger engine exists
            if (device.DebugEngine == null)
            {
                device.CreateDebugEngine();
            }

            var networkConfigurationToSave = configuration.BuildNetworkConfiguration();
            var profilesToDelete = configuration.WifiProfilesToDelete;
            var profilesToSave = configuration.WifiProfilesToSave;
            var profilesToAdd = configuration.WifiProfilesToAdd;

            // what was written, and the step that failed, for telemetry
            var saved = new NetworkConfigSavedCounts { WifiProfiles = configuration.WifiProfiles.Count };
            string failedStep = null;
            string error = null;
            var result = ConfigurationOperationError.Success;

            try
            {
                MessageCentre.StartProgressMessage($"Uploading network configuration to {description}...");

                // deletes first, from the last slot, so the slots of the ones still to delete don't change
                foreach (var profile in profilesToDelete.OrderByDescending(p => p.Slot))
                {
                    MessageCentre.UpdateProgressMessage($"Deleting Wi-Fi profile {profile.SlotText} from {description}...");

                    // a profile that the network interface was using can be deleted: the user chose to
                    var operation = device.DebugEngine.DeleteConfigurationBlock(
                        DeviceConfiguration.DeviceConfigurationOption.Wireless80211Network,
                        profile.Slot.Value,
                        force: true);

                    if (!operation.Success)
                    {
                        result = operation.Error;
                        failedStep = "wireless_delete";
                        error = $"The Wi-Fi profile in slot {profile.SlotText} ({profile.Title}) wasn't deleted: {DescribeError(operation.Error)}";

                        return error;
                    }

                    configuration.MarkProfileDeleted(profile);
                    saved.WifiProfilesDeleted++;

                    MessageCentre.OutputMessage($"{description} Wi-Fi profile {profile.SlotText} deleted.");
                }

                if (configuration.IsNetworkModified)
                {
                    var operation = device.DebugEngine.ReplaceConfigurationBlock(networkConfigurationToSave, 0);

                    if (!operation.Success)
                    {
                        result = operation.Error;
                        failedStep = "network";
                        error = $"The network configuration wasn't saved: {DescribeError(operation.Error)}";

                        return error;
                    }

                    configuration.MarkNetworkSaved();
                    saved.Network = true;

                    MessageCentre.OutputMessage($"{description} network configuration updated.");
                }

                foreach (var profile in profilesToSave)
                {
                    MessageCentre.UpdateProgressMessage($"Uploading Wi-Fi profile {profile.SlotText} to {description}...");

                    // passwords can't be read back: an empty one keeps the password stored in the device
                    var operation = device.DebugEngine.ReplaceConfigurationBlock(
                        profile.ToModel(),
                        profile.Slot.Value,
                        keepPassword: profile.KeepsStoredPassword);

                    if (!operation.Success)
                    {
                        // the profiles written so far are kept, the user can retry the others
                        result = operation.Error;
                        failedStep = "wireless";
                        error = $"The Wi-Fi profile in slot {profile.SlotText} ({profile.Title}) wasn't saved: {DescribeError(operation.Error)}";

                        return error;
                    }

                    profile.MarkSaved(profile.Slot.Value, operation.Id);
                    saved.WifiProfilesSaved++;

                    MessageCentre.OutputMessage($"{description} Wi-Fi profile {profile.SlotText} updated.");
                }

                foreach (var profile in profilesToAdd)
                {
                    MessageCentre.UpdateProgressMessage($"Adding Wi-Fi profile {profile.Title} to {description}...");

                    var operation = device.DebugEngine.AddConfigurationBlock(profile.ToModel());

                    if (!operation.Success)
                    {
                        result = operation.Error;
                        failedStep = "wireless_add";
                        error = $"The Wi-Fi profile {profile.Title} wasn't added: {DescribeError(operation.Error)}";

                        return error;
                    }

                    profile.MarkSaved((uint)operation.BlockIndex.GetValueOrDefault(), operation.Id);
                    saved.WifiProfilesAdded++;

                    MessageCentre.OutputMessage($"{description} Wi-Fi profile {profile.SlotText} added.");
                }

                // is there a CA certificate bundle to upload, or to delete?
                if (configuration.RootCaToSave != null)
                {
                    MessageCentre.UpdateProgressMessage($"Uploading Root CA file to {description}...");

                    var operation = configuration.RootCaToSave.CertificateSize > 0
                        ? device.DebugEngine.StoreRootCaBundle(configuration.RootCaToSave.Certificate)
                        : device.DebugEngine.DeleteRootCaBundle();

                    // nothing to delete is fine
                    if (!operation.Success && operation.Error != ConfigurationOperationError.NotFound)
                    {
                        result = operation.Error;
                        failedStep = "rootCa";
                        error = $"The Root CA wasn't saved: {DescribeError(operation.Error)}";

                        return error;
                    }

                    saved.RootCa = true;
                }

                // is there a device certificate to upload, or to delete?
                if (configuration.DeviceCertificateToSave != null)
                {
                    MessageCentre.UpdateProgressMessage($"Uploading device certificate file to {description}...");

                    var operation = configuration.DeviceCertificateToSave.CertificateSize > 0
                        ? device.DebugEngine.StoreDeviceCertificate(configuration.DeviceCertificateToSave.Certificate)
                        : device.DebugEngine.DeleteDeviceCertificate();

                    // nothing to delete is fine
                    if (!operation.Success && operation.Error != ConfigurationOperationError.NotFound)
                    {
                        result = operation.Error;
                        failedStep = "deviceCertificate";
                        error = $"The device certificate wasn't saved: {DescribeError(operation.Error)}";

                        return error;
                    }

                    saved.DeviceCertificate = true;
                }

                configuration.MarkCertificatesSaved();

                return null;
            }
            catch (Exception ex)
            {
                // OK to catch all
                failedStep ??= "exception";
                error = $"Error saving the network configuration: {ex.Message}";

                ExtensionTelemetry.TrackException(ex, "deviceexplorer.networkconfig.save");

                return error;
            }
            finally
            {
                if (error != null)
                {
                    MessageCentre.OutputMessage($"Error updating {description} network configuration. {error}");
                }

                MessageCentre.StopProgressMessage();

                TrackNetworkConfigSaved(networkConfigurationToSave, failedStep, result, saved);
            }
        }

        /// <summary>
        /// Explains why a configuration operation failed, for the user.
        /// </summary>
        private static string DescribeError(ConfigurationOperationError error)
        {
            switch (error)
            {
                case ConfigurationOperationError.MaxCount:
                    return "the device can't store more of these.";

                case ConfigurationOperationError.NoSpace:
                    return "there isn't enough room in the configuration storage of the device.";

                case ConfigurationOperationError.OutOfMemory:
                    return "the device doesn't have enough memory to do it.";

                case ConfigurationOperationError.InvalidBlock:
                    return "the device didn't accept the values.";

                case ConfigurationOperationError.DuplicateId:
                    return "there is already a profile with the same Id.";

                case ConfigurationOperationError.InUse:
                    return "the network interface is using it.";

                case ConfigurationOperationError.NotSupported:
                    return "the device doesn't support it.";

                case ConfigurationOperationError.StorageError:
                    return "the configuration storage of the device reported an error.";

                case ConfigurationOperationError.FirmwareUpdateRequired:
                    return "the device firmware has to be updated.";

                case ConfigurationOperationError.NoReply:
                    return "the device didn't reply.";

                default:
                    return $"{error}.";
            }
        }

        #endregion

        #region device watchers and options

        /// <summary>
        /// Rescans the devices.
        /// </summary>
        public static void RescanDevices()
        {
            if (!CanRescan)
            {
                return;
            }

            ExtensionTelemetry.TrackEvent("DeviceExplorerCommand", new TelemetryProperties { { "command", "rescan" } });

            // the rescan is enabled again when the device enumeration completes
            SetEnumerating(true);

            // the search starts first: the enumeration can complete before the scan call returns
            MessageCentre.StartDeviceSearch();

            try
            {
                s_nanoDeviceCommService.DebugClient.ReScanDevices();
            }
            catch (Exception ex)
            {
                // empty on purpose, exceptions can happen during rescan
                ExtensionTelemetry.TrackException(ex, "deviceexplorer.rescan");

                // no enumeration will complete
                MessageCentre.StopDeviceSearch();

                // OK to enable rescan here, in case an exception occurs
                SetEnumerating(false);
            }
        }

        /// <summary>
        /// Enables or disables the device watchers. The value is persisted per user.
        /// </summary>
        public static void SetDeviceWatchersDisabled(bool disabled)
        {
            if (NanoSettings.DeviceWatchersDisabled == disabled)
            {
                return;
            }

            // save new status
            NanoSettings.DeviceWatchersDisabled = disabled;

            ExtensionTelemetry.TrackEvent("DeviceExplorerCommand", new TelemetryProperties
            {
                { "command", "disableDeviceWatchers" },
                { "value", disabled },
            });

            // call device port API
            if (!disabled)
            {
                MessageCentre.InternalErrorWriteLine("Starting device watchers");

                // rescan is enabled again when the device enumeration completes
                SetEnumerating(true);

                // the search starts first: the enumeration can complete before the call returns
                MessageCentre.StartDeviceSearch();

                try
                {
                    s_nanoDeviceCommService.DebugClient.StartDeviceWatchers();
                }
                catch
                {
                    // no enumeration will complete
                    MessageCentre.StopDeviceSearch();
                    SetEnumerating(false);

                    throw;
                }
            }
            else
            {
                MessageCentre.InternalErrorWriteLine("Stopping device watchers");

                // not searching anymore, even if stopping the watchers takes a while
                SetEnumerating(false);

                // a search in progress will never complete
                MessageCentre.StopDeviceSearch();

                s_nanoDeviceCommService.DebugClient.StopDeviceWatchers();

                ViewModel.ResetEnumerationFlag();

                MessageCentre.OutputMessage(Environment.NewLine);
                MessageCentre.OutputMessage("***********************************************************************************");
                MessageCentre.OutputMessage("** Device Watchers are DISABLED. You won't be able to connect to any nanoDevice. **");
                MessageCentre.OutputMessage("***********************************************************************************");
                MessageCentre.OutputMessage(Environment.NewLine);
            }
        }

        /// <summary>
        /// Shows or hides the internal errors of the extension in the output pane. The value is persisted per user.
        /// </summary>
        public static void SetShowInternalErrors(bool show)
        {
            if (NanoSettings.ShowInternalErrors == show)
            {
                return;
            }

            // save new status
            NanoSettings.ShowInternalErrors = show;

            ExtensionTelemetry.TrackEvent("DeviceExplorerCommand", new TelemetryProperties
            {
                { "command", "showInternalErrors" },
                { "value", show },
            });
        }

        #endregion

        #region network devices

        /// <summary>
        /// The device is connected through the network.
        /// </summary>
        public static bool IsNetworkDevice(NanoDeviceBase device) => device?.Transport == TransportType.TcpIp;

        /// <summary>
        /// The device doesn't accept the connection because its token is missing or was rejected. It's listed, but it can't be used until it's given the right one.
        /// </summary>
        public static bool IsLocked(NanoDeviceBase device) =>
            device != null
            && device.AuthenticationState != DeviceAuthenticationState.Authenticated;

        /// <summary>
        /// The selected device is locked and its token can be entered.
        /// </summary>
        public static bool CanEnterDeviceToken => !IsBusy && IsLocked(ViewModel?.SelectedDevice);

        /// <summary>
        /// Asks for the token of the selected device, which is locked, stores it and authenticates again.
        /// </summary>
        public static async Task EnterDeviceTokenAsync()
        {
            var device = ViewModel?.SelectedDevice;

            if (!IsLocked(device))
            {
                return;
            }

            ExtensionTelemetry.TrackEvent("DeviceExplorerCommand", new TelemetryProperties
            {
                { "command", "enterDeviceToken" },
                { "state", device.AuthenticationState.ToString() },
            });

            string description = device.Description;
            string deviceId = device.ConnectionId;

            BeginOperation($"Authenticating {description}...");

            try
            {
                await Task.Run(() =>
                {
                    if (!NetworkDeviceAuthentication.PromptAndStore(deviceId, description, wasRejected: device.AuthenticationState == DeviceAuthenticationState.TokenRejected))
                    {
                        return;
                    }

                    // the user gave the token explicitly: it's sent even if it's the one the device rejected before
                    DeviceAuthenticationState state = device.RetryAuthentication(force: true);

                    switch (state)
                    {
                        case DeviceAuthenticationState.Authenticated:
                            Report($"{device.Description} accepted the token.");
                            break;

                        case DeviceAuthenticationState.TokenRejected:
                            Report($"{description} rejected the token. Check it and try again.", isWarning: true);
                            break;

                        default:
                            Report($"{description} still requires its token, or it didn't answer. Try again in a few seconds.", isWarning: true);
                            break;
                    }
                });
            }
            catch (Exception ex)
            {
                // OK to catch all
                ExtensionTelemetry.TrackException(ex, "deviceexplorer.enterdevicetoken");

                Report($"Error authenticating {description}: {ex.Message}", isWarning: true);
            }
            finally
            {
                EndOperation();
            }
        }

        #endregion

        #region virtual device

        /// <summary>
        /// Enables or disables the virtual device. The value is persisted per user.
        /// Enabling it starts it, installing or updating the nanoclr tool first if needed. Disabling it stops it.
        /// </summary>
        public static void SetVirtualDeviceEnabled(bool enabled)
        {
            if (NanoSettings.VirtualDeviceEnabled == enabled)
            {
                return;
            }

            ExtensionTelemetry.TrackEvent("DeviceExplorerCommand", new TelemetryProperties
            {
                { "command", "virtualDevice" },
                { "value", enabled },
            });

            // the virtual device is started or stopped when the setting changes
            NanoSettings.VirtualDeviceEnabled = enabled;
        }

        /// <summary>
        /// Stops the virtual device and starts it again.
        /// </summary>
        public static Task RestartVirtualDeviceAsync()
        {
            ExtensionTelemetry.TrackEvent("DeviceExplorerCommand", new TelemetryProperties { { "command", "restartVirtualDevice" } });

            return RunVirtualDeviceOperationAsync(
                "Restarting the virtual device...",
                async service =>
                {
                    if (service.VirtualDeviceIsRunning)
                    {
                        service.StopVirtualDevice();
                    }

                    await service.StartVirtualDeviceAsync(true, "deviceexplorer.restart");
                });
        }

        /// <summary>
        /// Updates the nanoclr tool and the nanoCLR image of the virtual device. A running virtual device is stopped during the update and started again.
        /// </summary>
        public static Task UpdateNanoClrAsync()
        {
            ExtensionTelemetry.TrackEvent("DeviceExplorerCommand", new TelemetryProperties { { "command", "updateNanoClr" } });

            return RunVirtualDeviceOperationAsync(
                "Updating nanoCLR...",
                async service =>
                {
                    bool wasRunning = service.VirtualDeviceIsRunning;

                    if (wasRunning)
                    {
                        service.StopVirtualDevice();
                    }

                    service.InstallNanoClrTool();

                    if (service.NanoClrIsInstalled)
                    {
                        service.UpdateNanoClr();
                    }

                    if (wasRunning)
                    {
                        await service.StartVirtualDeviceAsync(true, "deviceexplorer.update");
                    }
                });
        }

        private static void OnSettingChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(NanoSettings.VirtualDeviceEnabled)
                && !s_revertingVirtualDeviceEnabled)
            {
                _ = ApplyVirtualDeviceEnabledAsync();
            }

            RaiseStateChanged();
        }

        // starts or stops the virtual device, to match its setting
        private static Task ApplyVirtualDeviceEnabledAsync()
        {
            bool enable = NanoSettings.VirtualDeviceEnabled;

            return RunVirtualDeviceOperationAsync(
                enable ? "Starting the virtual device..." : "Stopping the virtual device...",
                async service =>
                {
                    // the setting can have changed again while waiting for the previous operation
                    enable = NanoSettings.VirtualDeviceEnabled;

                    if (enable && !service.VirtualDeviceIsRunning)
                    {
                        service.InstallNanoClrTool();

                        if (!service.NanoClrIsInstalled)
                        {
                            MessageCentre.OutputVirtualDeviceMessage("ERROR: the nanoclr tool isn't installed, the virtual device can't be started.");
                        }

                        if (!service.NanoClrIsInstalled
                            || !await service.StartVirtualDeviceAsync(true, "deviceexplorer"))
                        {
                            // the toggle shows that it isn't running, the reason is in the Output window
                            // it's already stopped: the change of the setting doesn't need to be applied
                            s_revertingVirtualDeviceEnabled = true;

                            try
                            {
                                NanoSettings.VirtualDeviceEnabled = false;
                            }
                            finally
                            {
                                s_revertingVirtualDeviceEnabled = false;
                            }
                        }
                    }
                    else if (!enable && service.VirtualDeviceIsRunning)
                    {
                        service.StopVirtualDevice();
                    }
                });
        }

        private static async Task RunVirtualDeviceOperationAsync(string progressText, Func<IVirtualDeviceService, Task> operation)
        {
            var service = s_virtualDeviceService;

            if (service is null)
            {
                return;
            }

            Interlocked.Increment(ref s_runningVirtualDeviceOperations);
            BeginOperation(progressText);

            try
            {
                await Task.Run(async delegate
                {
                    await s_virtualDeviceLock.WaitAsync();

                    try
                    {
                        // the virtual device can still be set up after Visual Studio started
                        while (service.IsOperationRunning)
                        {
                            await Task.Delay(500);
                        }

                        await operation(service);
                    }
                    catch (Exception ex)
                    {
                        // OK to catch all
                        MessageCentre.InternalErrorWriteLine($"VirtualDevice: {ex.Message}");

                        ExtensionTelemetry.TrackException(ex, "deviceexplorer.virtualdevice");
                    }
                    finally
                    {
                        s_virtualDeviceLock.Release();
                    }
                });
            }
            finally
            {
                Interlocked.Decrement(ref s_runningVirtualDeviceOperations);
                EndOperation();
            }
        }

        #endregion

        #region device details

        /// <summary>
        /// Gets the details of <paramref name="device"/> known without connecting to it: from the device enumeration and from the last capabilities query.
        /// </summary>
        public static IReadOnlyList<KeyValuePair<string, string>> GetDeviceDetails(NanoDeviceBase device)
        {
            var details = new List<KeyValuePair<string, string>>();

            if (device is null)
            {
                return details;
            }

            void Add(string name, string value)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    details.Add(new KeyValuePair<string, string>(name, value));
                }
            }

            try
            {
                Add("Device", device.Description);
                Add("Target", device.TargetName);
                Add("Platform", device.Platform);
                Add("Connection", $"{device.Transport} {device.ConnectionId}".Trim());
                Add("CLR version", KnownVersion(device.CLRVersion));

                if (device.DeviceInfo is { Valid: true } deviceInfo)
                {
                    Add("Firmware", KnownVersion(deviceInfo.SolutionBuildVersion));
                    Add("Firmware info", deviceInfo.SolutionBuildInfo);
                    Add("HAL", KnownVersion(deviceInfo.HalBuildVersion));
                    Add("Target framework", KnownVersion(deviceInfo.TargetFrameworkVersion));
                }

                Add("Booter", DescribeBooter(device));
                Add("nanoBooter version", device.HasNanoBooter ? KnownVersion(device.BooterVersion) : null);
                Add("Serial number", device.SerialNumber);

                AddMcubootDetails(device, Add);
            }
            catch (Exception ex)
            {
                // the device can be gone while reading its properties
                MessageCentre.InternalErrorWriteLine($"Error reading details of {device.Description}: {ex.Message}");
            }

            return details;
        }

        /// <summary>
        /// The data read from <paramref name="device"/>, <see langword="null"/> if it wasn't read yet or it changed since.
        /// </summary>
        public static DeviceCapabilitiesData GetCachedCapabilitiesData(NanoDeviceBase device)
        {
            if (device is null)
            {
                return null;
            }

            lock (s_capabilitiesCache)
            {
                return s_capabilitiesCache.TryGetValue(device, out var data) ? data : null;
            }
        }

        /// <summary>
        /// The capabilities of <paramref name="device"/> as text, <see langword="null"/> if they weren't read yet or they changed since.
        /// </summary>
        public static string GetCachedCapabilities(NanoDeviceBase device) => GetCachedCapabilitiesData(device)?.Text;

        /// <summary>
        /// Gets the details of <paramref name="device"/> as text, to be copied into a bug report.
        /// </summary>
        public static string GetDeviceDetailsText(NanoDeviceBase device)
        {
            var text = new StringBuilder();

            foreach (var detail in GetDeviceDetails(device))
            {
                text.AppendLine($"{detail.Key}: {detail.Value}");
            }

            var capabilities = GetCachedCapabilities(device);

            if (!string.IsNullOrEmpty(capabilities))
            {
                text.AppendLine();
                text.AppendLine(capabilities.Trim());
            }

            return text.ToString();
        }

        /// <summary>
        /// <see langword="true"/> if <paramref name="device"/> was found running the MCUboot SMP client: it can't be connected with the wire protocol.
        /// </summary>
        public static bool IsMcubootSmp(NanoDeviceBase device) => device?.IsMcubootSmp == true;

        private static void AddMcubootDetails(NanoDeviceBase device, Action<string, string> add)
        {
            var smpDeviceInfo = device.McubootSmpInfo?.DeviceInfo;

            if (smpDeviceInfo != null)
            {
                add("MCUboot", smpDeviceInfo.McubootVersion);
                add("nanoMCUboot", smpDeviceInfo.NanoMcubootVersion);
                add("CLR version", smpDeviceInfo.ClrVersion);
                add("OEM", smpDeviceInfo.OemInfo);
                add("Deployment available", smpDeviceInfo.DeploymentAvailable ? "Yes" : "No");
            }

            foreach (var slot in GetMcubootSlots(device))
            {
                add($"{slot.Image} {slot.Slot}", string.IsNullOrEmpty(slot.State) ? slot.Version : $"{slot.Version} ({slot.State})");
            }

            if (!string.IsNullOrEmpty(device.McubootSmpInfo?.ImageListError))
            {
                add("Image list", device.McubootSmpInfo.ImageListError);
            }
        }

        /// <summary>
        /// The state of the MCUboot image slots of <paramref name="device"/>.
        /// Devices found by SMP report it on discovery, for the other ones it's the data read by the last capabilities query.
        /// </summary>
        internal static IReadOnlyList<McubootSlotInfo> GetMcubootSlots(NanoDeviceBase device)
        {
            var slots = new List<McubootSlotInfo>();

            if (device is null)
            {
                return slots;
            }

            if (device.IsMcubootSmp)
            {
                foreach (var image in device.McubootSmpInfo?.Images ?? new List<nanoFramework.Tools.Debugger.Mcumgr.McumgrImageInfo>())
                {
                    var flags = new List<string>();

                    if (image.Active) flags.Add("active");
                    if (image.Confirmed) flags.Add("confirmed");
                    if (image.Pending) flags.Add("pending");
                    if (image.Permanent) flags.Add("permanent");
                    if (image.Bootable) flags.Add("bootable");

                    slots.Add(new McubootSlotInfo(image.Image, image.Slot, image.Version, string.Join(", ", flags)));
                }
            }
            else if (GetCachedCapabilitiesData(device)?.ImageInfo is { } entries)
            {
                foreach (var entry in entries)
                {
                    var flags = new List<string>();
                    var state = (MonitorImageStateFlags)entry.Flags;

                    if (state.HasFlag(MonitorImageStateFlags.Active)) flags.Add("active");
                    if (state.HasFlag(MonitorImageStateFlags.Confirmed)) flags.Add("confirmed");
                    if (state.HasFlag(MonitorImageStateFlags.Pending)) flags.Add("pending");

                    var version = entry.ValidHeader == 0
                        ? "empty"
                        : $"{entry.Version.MajorVersion}.{entry.Version.MinorVersion}.{entry.Version.RevisionNumber}" + (entry.Version.BuildNumber > 0 ? $"+{entry.Version.BuildNumber}" : string.Empty);

                    slots.Add(new McubootSlotInfo(entry.ImageIndex, entry.SlotIndex, version, string.Join(", ", flags)));
                }
            }

            return slots;
        }

        // versions are 0.0 until the device is queried
        private static string KnownVersion(Version version) =>
            version is null || version.Major == 0 && version.Minor == 0 && version.Build <= 0 && version.Revision <= 0 ? null : version.ToString();

        private static string DescribeBooter(NanoDeviceBase device)
        {
            var booters = new List<string>();

            if (device.HasNanoBooter)
            {
                booters.Add("nanoBooter");
            }

            if (device.HasProprietaryBooter)
            {
                booters.Add("proprietary bootloader");
            }

            if (device.HasMCUboot)
            {
                booters.Add("MCUboot");
            }

            return booters.Count > 0 ? string.Join(", ", booters) : "none";
        }

        #endregion

        #region helpers

        private static async Task RunDeviceOperationAsync(
            string operationName,
            string progressMessageFormat,
            bool connect,
            Func<NanoDeviceBase, string, TelemetryOperation, Task> operation,
            bool quiet = false)
        {
            var device = ViewModel.SelectedDevice;

            if (device is null || !CanRunDeviceOperation)
            {
                return;
            }

            var description = device.Description;

            BeginOperation(string.Format(progressMessageFormat, description));

            await Task.Run(async delegate
            {
                using TelemetryOperation telemetry = ExtensionTelemetry.StartOperation(operationName);

                GlobalExclusiveDeviceAccess exclusiveAccess = null;
                try
                {
                    telemetry.SetProperties(ExtensionTelemetry.DeviceProperties(device));

                    // Get exclusive access to the device, but don't wait forever
                    exclusiveAccess = GlobalExclusiveDeviceAccess.TryGet(device, ExclusiveAccessTimeout);
                    if (exclusiveAccess is null)
                    {
                        if (!quiet)
                        {
                            Report($"Cannot access {description}, another application is using the device.", isWarning: true);
                        }

                        telemetry.Complete("NoExclusiveAccess");

                        return;
                    }

                    // check if debugger engine exists
                    if (device.DebugEngine == null && !device.IsMcubootSmp)
                    {
                        device.CreateDebugEngine();
                    }

                    // connect to the device
                    if (connect && !device.IsMcubootSmp && !NetworkDeviceAuthentication.Run(device, () => device.DebugEngine.Connect()))
                    {
                        if (!quiet)
                        {
                            ReportNotResponding(description, telemetry);
                        }

                        return;
                    }

                    await operation(device, description, telemetry);
                }
                catch (Exception ex)
                {
                    // OK to catch all
                    telemetry.Fail(ex, operationName);
                }
                finally
                {
                    // disconnect device
                    device.DebugEngine?.Stop(true);

                    exclusiveAccess?.Dispose();

                    EndOperation();
                }
            });
        }

        private static bool ReadCapabilities(NanoDeviceBase device, DeviceExplorerViewModel deviceExplorer)
        {
            try
            {
                // check that we are in CLR
                if (device.DebugEngine.IsConnectedTonanoCLR)
                {
                    // get device info
                    var deviceInfo = device.GetDeviceInfo(true);
                    var memoryMap = device.DebugEngine.MemoryMap;
                    var flashMap = device.DebugEngine.FlashSectorMap;
                    var deploymentMap = device.DebugEngine.GetDeploymentMap();

                    // we have to have a valid device info
                    if (!deviceInfo.Valid)
                    {
                        return false;
                    }

                    // load view model properties for maps
                    deviceExplorer.DeviceMemoryMap = new StringBuilder(memoryMap?.ToStringForOutput() ?? "Empty");
                    deviceExplorer.DeviceFlashSectorMap = new StringBuilder(flashMap?.ToStringForOutput() ?? "Empty");
                    deviceExplorer.DeviceDeploymentMap = new StringBuilder(deploymentMap?.ToStringForOutput() ?? "Empty");

                    // load view model property for system
                    deviceExplorer.DeviceSystemInfo = new StringBuilder(deviceInfo?.ToString() ?? "Empty");

                    // MCUboot devices report the state of their image slots
                    List<Commands.Monitor_ImageInfo.Entry> imageInfo = device.HasMCUboot ? device.DebugEngine.GetImageInfo() : null;

                    // the same data, for the Properties window
                    StoreCapabilities(new DeviceCapabilitiesData(
                        device,
                        ConnectionSource.nanoCLR,
                        deviceInfo,
                        memoryMap,
                        flashMap,
                        deploymentMap,
                        device.DebugEngine.Capabilities,
                        null,
                        deviceInfo.ToString(),
                        imageInfo));
                }
                else
                {
                    // we are in booter, can only get TargetInfo
                    var deviceInfo = device.DebugEngine?.TargetInfo;

                    // we have to have a valid device info
                    if (deviceInfo == null)
                    {
                        return false;
                    }

                    deviceExplorer.TargetInfo = new StringBuilder(deviceInfo.ToString() ?? "Empty");

                    StoreCapabilities(new DeviceCapabilitiesData(
                        device,
                        ConnectionSource.nanoBooter,
                        null,
                        null,
                        null,
                        null,
                        null,
                        deviceInfo.ToString(),
                        deviceInfo.ToString()));
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        // connects to the device and reads its capabilities into the view model and the cache
        private static bool ConnectAndReadCapabilities(NanoDeviceBase device, DeviceExplorerViewModel deviceExplorer)
        {
            // reset property to force that device capabilities are retrieved on next connection, until they are read
            deviceExplorer.LastDeviceConnectedHash = 0;

            if (!NetworkDeviceAuthentication.Run(device, () => device.DebugEngine.Connect(false, true)))
            {
                return false;
            }

            // keep device description hash code and the connection source, for the output of the capabilities
            deviceExplorer.LastDeviceConnectedHash = device.Description.GetHashCode();
            deviceExplorer.LastDeviceConnectionSource = device.DebugEngine.ConnectionSource;

            if (!ReadCapabilities(device, deviceExplorer))
            {
                deviceExplorer.LastDeviceConnectedHash = 0;

                return false;
            }

            return true;
        }

        private static void StoreCapabilities(DeviceCapabilitiesData data)
        {
            var available = ViewModel?.AvailableDevicesSnapshot;

            lock (s_capabilitiesCache)
            {
                // the devices that are gone are forgotten
                foreach (var device in s_capabilitiesCache.Keys.Where(d => available != null && !available.Contains(d)).ToList())
                {
                    s_capabilitiesCache.Remove(device);
                }

                s_capabilitiesCache[data.Device] = data;
            }
        }

        private static void OutputCapabilities(DeviceExplorerViewModel deviceExplorer)
        {
            if (deviceExplorer.LastDeviceConnectionSource == ConnectionSource.nanoCLR)
            {
                // CLR, output full details
                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage("System Information");
                MessageCentre.OutputMessage(deviceExplorer.DeviceSystemInfo.ToString());

                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage(deviceExplorer.DeviceMemoryMap.ToString());

                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage(deviceExplorer.DeviceFlashSectorMap.ToString());

                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage("Deployment Map");
                MessageCentre.OutputMessage(deviceExplorer.DeviceDeploymentMap.ToString());
                MessageCentre.OutputMessage(string.Empty);
            }
            else if (deviceExplorer.LastDeviceConnectionSource == ConnectionSource.nanoBooter)
            {
                // booter, can only output minimal details
                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage(string.Empty);
                MessageCentre.OutputMessage("Target Information");
                MessageCentre.OutputMessage(deviceExplorer.TargetInfo.ToString());
            }
        }

        /// <summary>
        /// Records which kind of configuration was saved. Only flags, counts and the result, never addresses, SSIDs, passwords or certificates.
        /// </summary>
        private static void TrackNetworkConfigSaved(
            DeviceConfiguration.NetworkConfigurationProperties configuration,
            string failedStep,
            ConfigurationOperationError result,
            NetworkConfigSavedCounts saved)
        {
            ExtensionTelemetry.TrackEvent("NetworkConfigSaved", new TelemetryProperties
            {
                { "dhcp", configuration.StartupAddressMode == AddressMode.DHCP },
                { "wireless", configuration.InterfaceType == NetworkInterfaceType.Wireless80211 },
                { "network_saved", saved.Network },
                { "wifi_profiles", saved.WifiProfiles },
                { "wifi_profiles_saved", saved.WifiProfilesSaved },
                { "wifi_profiles_added", saved.WifiProfilesAdded },
                { "wifi_profiles_deleted", saved.WifiProfilesDeleted },
                { "root_ca_uploaded", saved.RootCa },
                { "device_cert_uploaded", saved.DeviceCertificate },
                { "failed_step", failedStep },
                { "result", result },
            });
        }

        /// <summary>
        /// What a save of the network configuration dialog wrote, for telemetry.
        /// </summary>
        private sealed class NetworkConfigSavedCounts
        {
            public bool Network { get; set; }

            public int WifiProfiles { get; set; }

            public int WifiProfilesSaved { get; set; }

            public int WifiProfilesAdded { get; set; }

            public int WifiProfilesDeleted { get; set; }

            public bool RootCa { get; set; }

            public bool DeviceCertificate { get; set; }
        }

        private static void ReportNotResponding(string description, TelemetryOperation telemetry)
        {
            Report($"{description} is not responding, please reboot the device.", isWarning: true);

            telemetry.Complete("NotConnecting");
        }

        private static void Report(string message, bool isWarning = false)
        {
            MessageCentre.OutputMessage(message);
        }

        private static void BeginOperation(string text)
        {
            Interlocked.Increment(ref s_runningOperations);
            Volatile.Write(ref s_operationText, text);

            MessageCentre.StartProgressMessage(text);

            RaiseStateChanged();
        }

        private static void SetOperationText(string text)
        {
            Volatile.Write(ref s_operationText, text);

            RaiseStateChanged();
        }

        private static void EndOperation()
        {
            // pairs with the progress message started by BeginOperation
            MessageCentre.StopProgressMessage();

            if (Interlocked.Decrement(ref s_runningOperations) == 0)
            {
                Volatile.Write(ref s_operationText, null);
            }

            RaiseStateChanged();
        }

        private static void SetEnumerating(bool value)
        {
            Volatile.Write(ref s_isEnumerating, value);

            RaiseStateChanged();
        }

        private static void OnSelectedDeviceChanged()
        {
            s_nanoDeviceCommService?.SelectDevice(ViewModel.SelectedDevice?.Description);

            RaiseStateChanged();
        }

        private static void OnDeviceEnumerationCompleted()
        {
            SetEnumerating(false);
        }

        private static void RaiseStateChanged() => StateChanged?.Invoke(null, EventArgs.Empty);

        #endregion
    }

    /// <summary>
    /// The data read from a device by the last capabilities query.
    /// </summary>
    internal sealed class DeviceCapabilitiesData
    {
        public DeviceCapabilitiesData(
            NanoDeviceBase device,
            ConnectionSource connectionSource,
            INanoFrameworkDeviceInfo deviceInfo,
            List<Commands.Monitor_MemoryMap.Range> memoryMap,
            List<Commands.Monitor_FlashSectorMap.FlashSectorData> flashSectorMap,
            List<Commands.Monitor_DeploymentMap.DeploymentData> deploymentMap,
            CLRCapabilities capabilities,
            string targetInfo,
            string text,
            List<Commands.Monitor_ImageInfo.Entry> imageInfo = null)
        {
            Device = device;
            ConnectionSource = connectionSource;
            DeviceInfo = deviceInfo;
            MemoryMap = memoryMap;
            FlashSectorMap = flashSectorMap;
            DeploymentMap = deploymentMap;
            Capabilities = capabilities;
            TargetInfo = targetInfo;
            Text = text;
            ImageInfo = imageInfo;
        }

        /// <summary>
        /// The state of the MCUboot image slots, <see langword="null"/> if the device doesn't use MCUboot.
        /// </summary>
        public List<Commands.Monitor_ImageInfo.Entry> ImageInfo { get; }

        public NanoDeviceBase Device { get; }

        public ConnectionSource ConnectionSource { get; }

        public INanoFrameworkDeviceInfo DeviceInfo { get; }

        public List<Commands.Monitor_MemoryMap.Range> MemoryMap { get; }

        public List<Commands.Monitor_FlashSectorMap.FlashSectorData> FlashSectorMap { get; }

        public List<Commands.Monitor_DeploymentMap.DeploymentData> DeploymentMap { get; }

        public CLRCapabilities Capabilities { get; }

        public string TargetInfo { get; }

        /// <summary>
        /// The capabilities as text, as they are output.
        /// </summary>
        public string Text { get; }
    }

    /// <summary>
    /// The state of an image slot of a device that uses MCUboot.
    /// </summary>
    internal sealed class McubootSlotInfo
    {
        public McubootSlotInfo(int image, int slot, string version, string state)
        {
            // image 0 is the nanoCLR, 1 is the deployment
            Image = image == 0 ? "CLR" : image == 1 ? "Deployment" : $"Image {image}";
            Slot = slot == 0 ? "primary" : slot == 1 ? "secondary" : $"slot {slot}";
            Version = string.IsNullOrEmpty(version) ? "unknown" : version;
            State = state;
        }

        public string Image { get; }

        public string Slot { get; }

        public string Version { get; }

        public string State { get; }
    }
}
