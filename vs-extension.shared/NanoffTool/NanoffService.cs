//
// Copyright (c) .NET Foundation and Contributors
// See LICENSE file in the project root for full license information.
//

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json;
using Task = System.Threading.Tasks.Task;

namespace nanoFramework.Tools.VisualStudio.Extension
{
    /// <summary>
    /// Runs the nanoff .NET tool (nanoFramework firmware flasher), installing or updating it first if needed.
    /// </summary>
    /// <remarks>
    /// nanoff takes the <c>GlobalExclusiveDeviceAccess</c> of the serial port it uses, so callers must not hold it while running a command.
    /// </remarks>
    internal static class NanoffService
    {
        /// <summary>
        /// Oldest nanoff version that the extension works with: 3.0.0-preview.15.
        /// </summary>
        /// <remarks>
        /// The revision is the preview number, see <see cref="ParseVersion"/>.
        /// </remarks>
        internal static readonly Version MinimumVersion = new Version(3, 0, 0, 15);

        // ExitCodes.E6002 @ nanoff
        private const int ExitCodeDeviceInUse = 6002;

        private const string PackageIndexUrl = "https://api.nuget.org/v3-flatcontainer/nanoff/index.json";
        private const string SdkDownloadUrl = "https://dotnet.microsoft.com/download/dotnet/10.0";
        private const string ManualInstallCommand = "dotnet tool update -g nanoff --prerelease";
        private const int RequiredSdkMajorVersion = 10;

        private static readonly SemaphoreSlim s_gate = new SemaphoreSlim(1, 1);

        // set once nanoff is available, for the rest of the session
        private static string s_toolPath;

        /// <summary>
        /// Makes sure that nanoff can be run, installing or updating it if needed. Problems are reported to the user.
        /// </summary>
        /// <returns><see langword="true"/> if nanoff can be run.</returns>
        public static async Task<bool> EnsureAvailableAsync(CancellationToken cancellationToken = default)
        {
            await TaskScheduler.Default;

            await s_gate.WaitAsync(cancellationToken);

            try
            {
                if (s_toolPath != null && File.Exists(s_toolPath))
                {
                    return true;
                }

                string toolPath = FindTool();
                Version installedVersion = await GetVersionAsync(toolPath, cancellationToken);

                if (installedVersion != null && installedVersion >= MinimumVersion)
                {
                    Version latestVersion = await GetLatestVersionAsync(cancellationToken);

                    if (latestVersion != null
                        && latestVersion > installedVersion
                        && await IsSdkInstalledAsync(cancellationToken))
                    {
                        // the installed version is good enough if this fails
                        await InstallOrUpdateAsync(true, cancellationToken);

                        string updatedToolPath = FindTool();

                        if (await IsUsableAsync(updatedToolPath, cancellationToken))
                        {
                            toolPath = updatedToolPath;
                        }
                        else if (!await IsUsableAsync(toolPath, cancellationToken))
                        {
                            await ReportUnavailableAsync(
                                "The nanoff tool couldn't be updated and can't be run. See the output window for details.",
                                cancellationToken);

                            return false;
                        }
                    }
                }
                else
                {
                    if (!await IsSdkInstalledAsync(cancellationToken))
                    {
                        await ReportUnavailableAsync(
                            $"The nanoff tool requires the .NET {RequiredSdkMajorVersion} SDK, which wasn't found.",
                            cancellationToken);

                        return false;
                    }

                    bool installed = await InstallOrUpdateAsync(installedVersion != null, cancellationToken);

                    toolPath = FindTool();
                    installedVersion = await GetVersionAsync(toolPath, cancellationToken);

                    if (!installed || installedVersion == null || installedVersion < MinimumVersion)
                    {
                        await ReportUnavailableAsync(
                            "The nanoff tool couldn't be installed. See the output window for details.",
                            cancellationToken);

                        return false;
                    }
                }

                s_toolPath = toolPath;

                return true;
            }
            finally
            {
                s_gate.Release();
            }
        }

        /// <summary>
        /// Runs a nanoff command, writing its output to the firmware update output pane.
        /// </summary>
        /// <param name="arguments">The arguments of the command, one item each, without quoting.</param>
        /// <param name="cancellationToken">Cancels the command, which kills the nanoff process.</param>
        /// <returns>The result of the command, or <see langword="null"/> if nanoff isn't available.</returns>
        public static async Task<NanoffResult> RunAsync(IEnumerable<string> arguments, CancellationToken cancellationToken = default)
        {
            if (!await EnsureAvailableAsync(cancellationToken))
            {
                return null;
            }

            var result = await Cli.Wrap(s_toolPath)
                .WithArguments(arguments.Concat(new[] { "--suppressnanoffversioncheck" }))
                .WithValidation(CommandResultValidation.None)
                .WithStandardOutputPipe(PipeTarget.ToDelegate(MessageCentre.OutputFirmwareUpdateMessage))
                .WithStandardErrorPipe(PipeTarget.ToDelegate(MessageCentre.OutputFirmwareUpdateMessage))
                .ExecuteAsync(cancellationToken);

            return new NanoffResult(result.ExitCode, result.ExitCode == ExitCodeDeviceInUse);
        }

        private static string FindTool()
        {
            const string executable = "nanoff.exe";

            // global tools folders first: a tool installed in this session may not be on the PATH of Visual Studio
            var homes = new[]
            {
                Environment.GetEnvironmentVariable("DOTNET_CLI_HOME"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };

            var folders = homes
                .Where(home => !string.IsNullOrWhiteSpace(home))
                .Select(home => home.Trim().Trim('"') + Path.DirectorySeparatorChar + Path.Combine(".dotnet", "tools"))
                .Concat((Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries));

            foreach (string folder in folders)
            {
                try
                {
                    string candidate = Path.Combine(folder.Trim().Trim('"'), executable);

                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // invalid PATH entry
                }
            }

            return null;
        }

        private static async Task<bool> IsUsableAsync(string toolPath, CancellationToken cancellationToken)
        {
            Version version = await GetVersionAsync(toolPath, cancellationToken);

            return version != null && version >= MinimumVersion;
        }

        // null if the tool isn't there or can't run, e.g. because the .NET runtime is missing
        private static async Task<Version> GetVersionAsync(string toolPath, CancellationToken cancellationToken)
        {
            if (toolPath == null)
            {
                return null;
            }

            var result = await ExecuteAsync(toolPath, new[] { "--version", "--suppressnanoffversioncheck" }, TimeSpan.FromSeconds(30), cancellationToken);

            if (result == null || result.ExitCode != 0)
            {
                return null;
            }

            // --version is written to the standard error
            return ParseVersion(result.StandardError + result.StandardOutput);
        }

        // "3.0.0-preview.15" is 3.0.0.15, a stable version has the highest revision so that it's newer than its previews
        private static Version ParseVersion(string text)
        {
            var match = Regex.Match(text, @"(?'version'\d+\.\d+\.\d+)(-preview\.(?'preview'\d+))?");

            if (!match.Success)
            {
                return null;
            }

            var version = new Version(match.Groups["version"].Value);
            int revision = match.Groups["preview"].Success ? int.Parse(match.Groups["preview"].Value) : int.MaxValue;

            return new Version(version.Major, version.Minor, version.Build, revision);
        }

        private static async Task<bool> IsSdkInstalledAsync(CancellationToken cancellationToken)
        {
            var result = await ExecuteAsync("dotnet", new[] { "--list-sdks" }, TimeSpan.FromSeconds(30), cancellationToken);

            return result != null
                && result.ExitCode == 0
                && Regex.Matches(result.StandardOutput, @"^(\d+)\.", RegexOptions.Multiline)
                    .Cast<Match>()
                    .Any(m => int.Parse(m.Groups[1].Value) >= RequiredSdkMajorVersion);
        }

        // latest version published on NuGet, previews included, null if it can't be read, e.g. when offline
        private static async Task<Version> GetLatestVersionAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                using var response = await httpClient.GetAsync(PackageIndexUrl, cancellationToken);
                response.EnsureSuccessStatusCode();

                var package = JsonConvert.DeserializeObject<PackageIndex>(await response.Content.ReadAsStringAsync());

                return package.Versions
                    .Select(ParseVersion)
                    .Max();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                MessageCentre.InternalErrorWriteLine($"nanoff: failed to check for a newer version. {ex.Message}");

                return null;
            }
        }

        private static async Task<bool> InstallOrUpdateAsync(bool isUpdate, CancellationToken cancellationToken)
        {
            using TelemetryOperation telemetry = ExtensionTelemetry.StartOperation("nanoff.install");

            telemetry.SetProperty("was_installed", isUpdate);

            MessageCentre.OutputFirmwareUpdateMessage(isUpdate ? "Updating nanoff..." : "Installing nanoff...");

            // "tool update" installs the tool when it isn't installed
            var result = await ExecuteAsync("dotnet", new[] { "tool", "update", "-g", "nanoff", "--prerelease" }, TimeSpan.FromMinutes(3), cancellationToken);

            if (result != null && result.ExitCode == 0)
            {
                MessageCentre.OutputFirmwareUpdateMessage(result.StandardOutput.Trim());

                telemetry.Complete(isUpdate ? "Updated" : "Installed", true);

                return true;
            }

            if (result != null)
            {
                telemetry.SetProperty("exit_code", result.ExitCode);

                MessageCentre.OutputFirmwareUpdateMessage(result.StandardError.Trim());
            }

            telemetry.Complete(TelemetryOperation.ResultFailed);

            MessageCentre.OutputFirmwareUpdateMessage($"ERROR: failed to install/update nanoff. To do it manually run: {ManualInstallCommand}");

            return false;
        }

        // null if the process can't be started or doesn't finish in time
        private static async Task<BufferedCommandResult> ExecuteAsync(
            string fileName,
            string[] arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            try
            {
                // run outside of the solution folder, so that its global.json and NuGet.Config don't apply
                return await Cli.Wrap(fileName)
                    .WithArguments(arguments)
                    .WithWorkingDirectory(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
                    .WithValidation(CommandResultValidation.None)
                    .ExecuteBufferedAsync(timeoutSource.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && (ex is Win32Exception || ex is OperationCanceledException))
            {
                MessageCentre.InternalErrorWriteLine($"nanoff: failed to run '{fileName}'. {ex.Message}");

                return null;
            }
        }

        private static async Task ReportUnavailableAsync(string message, CancellationToken cancellationToken)
        {
            MessageCentre.OutputFirmwareUpdateMessage($"ERROR: {message}");
            MessageCentre.OutputFirmwareUpdateMessage($"Get the .NET {RequiredSdkMajorVersion} SDK from {SdkDownloadUrl} and, if needed, run: {ManualInstallCommand}");

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            await new UnavailableInfoBar().ShowAsync(message);
        }

        private sealed class UnavailableInfoBar : IVsInfoBarUIEvents
        {
            private uint _eventsCookie;

            public async Task ShowAsync(string message)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                if (await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SVsShell)) is not IVsShell shell
                    || await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SVsInfoBarUIFactory)) is not IVsInfoBarUIFactory infoBarUIFactory)
                {
                    return;
                }

                if (shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out object hostObject) != 0
                    || hostObject is not IVsInfoBarHost host)
                {
                    return;
                }

                var model = new InfoBarModel(
                    new[]
                    {
                        new InfoBarTextSpan($".NET nanoFramework: {message} "),
                    },
                    new[]
                    {
                        new InfoBarHyperlink($"Get the .NET {RequiredSdkMajorVersion} SDK"),
                    },
                    KnownMonikers.StatusWarning,
                    isCloseButtonVisible: true);

                IVsInfoBarUIElement element = infoBarUIFactory.CreateInfoBar(model);
                element.Advise(this, out _eventsCookie);

                host.AddInfoBar(element);
            }

            public void OnClosed(IVsInfoBarUIElement infoBarUIElement)
            {
                ThreadHelper.ThrowIfNotOnUIThread();

                infoBarUIElement.Unadvise(_eventsCookie);
            }

            public void OnActionItemClicked(IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem)
            {
                ThreadHelper.ThrowIfNotOnUIThread();

                try
                {
                    Process.Start(new ProcessStartInfo(SdkDownloadUrl) { UseShellExecute = true });
                }
                catch
                {
                    // nothing to do here
                }
            }
        }

        private sealed class PackageIndex
        {
            public string[] Versions { get; set; }
        }
    }

    /// <summary>
    /// Outcome of a nanoff command.
    /// </summary>
    internal sealed class NanoffResult
    {
        public NanoffResult(int exitCode, bool isDeviceInUse)
        {
            ExitCode = exitCode;
            IsDeviceInUse = isDeviceInUse;
        }

        public int ExitCode { get; }

        public bool Success => ExitCode == 0;

        /// <summary>
        /// The serial port is being used, e.g. by a debug session or a deployment.
        /// </summary>
        public bool IsDeviceInUse { get; }
    }
}
