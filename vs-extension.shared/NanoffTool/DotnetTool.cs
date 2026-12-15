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
    /// A .NET global tool that the extension runs, installing or updating it first if needed.
    /// </summary>
    internal sealed class DotnetTool
    {
        private const string SdkDownloadUrl = "https://dotnet.microsoft.com/download/dotnet/10.0";
        private const int RequiredSdkMajorVersion = 10;

        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        // set once the tool is available, for the rest of the session
        private string _toolPath;

        /// <param name="packageId">The NuGet package of the tool, which is also the name of the tool.</param>
        /// <param name="minimumVersion">Oldest version that the extension works with, see <see cref="ParseVersion"/>.</param>
        /// <param name="versionArguments">The arguments that make the tool write its version.</param>
        /// <param name="output">Where the progress of the install and the update is written.</param>
        public DotnetTool(string packageId, Version minimumVersion, string[] versionArguments, Action<string> output)
        {
            PackageId = packageId;
            MinimumVersion = minimumVersion;
            VersionArguments = versionArguments;
            Output = output;
        }

        public string PackageId { get; }

        public Version MinimumVersion { get; }

        private string[] VersionArguments { get; }

        private Action<string> Output { get; }

        private string Executable => PackageId + ".exe";

        private string PackageIndexUrl => $"https://api.nuget.org/v3-flatcontainer/{PackageId}/index.json";

        private string ManualInstallCommand => $"dotnet tool update -g {PackageId} --prerelease";

        /// <summary>
        /// Makes sure that the tool can be run, installing or updating it if needed. Problems are reported to the user.
        /// </summary>
        /// <returns><see langword="true"/> if the tool can be run.</returns>
        public async Task<bool> EnsureAvailableAsync(CancellationToken cancellationToken = default)
        {
            await TaskScheduler.Default;

            await _gate.WaitAsync(cancellationToken);

            try
            {
                if (_toolPath != null && File.Exists(_toolPath))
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
                                $"The {PackageId} tool couldn't be updated and can't be run. See the output window for details.",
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
                            $"The {PackageId} tool requires the .NET {RequiredSdkMajorVersion} SDK, which wasn't found.",
                            cancellationToken);

                        return false;
                    }

                    bool installed = await InstallOrUpdateAsync(installedVersion != null, cancellationToken);

                    toolPath = FindTool();
                    installedVersion = await GetVersionAsync(toolPath, cancellationToken);

                    if (!installed || installedVersion == null || installedVersion < MinimumVersion)
                    {
                        await ReportUnavailableAsync(
                            $"The {PackageId} tool couldn't be installed. See the output window for details.",
                            cancellationToken);

                        return false;
                    }
                }

                _toolPath = toolPath;

                return true;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Runs the tool, installing or updating it first if needed.
        /// </summary>
        /// <param name="arguments">The arguments, one item each, without quoting.</param>
        /// <param name="output">Receives the lines that the tool writes, to its standard output and error.</param>
        /// <param name="cancellationToken">Cancels the command, which kills the process.</param>
        /// <returns>The exit code, or <see langword="null"/> if the tool isn't available.</returns>
        public async Task<int?> RunAsync(IEnumerable<string> arguments, Action<string> output, CancellationToken cancellationToken = default)
        {
            if (!await EnsureAvailableAsync(cancellationToken))
            {
                return null;
            }

            var result = await Cli.Wrap(_toolPath)
                .WithArguments(arguments)
                .WithValidation(CommandResultValidation.None)
                .WithStandardOutputPipe(PipeTarget.ToDelegate(output))
                .WithStandardErrorPipe(PipeTarget.ToDelegate(output))
                .ExecuteAsync(cancellationToken);

            return result.ExitCode;
        }

        private string FindTool()
        {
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
                    string candidate = Path.Combine(folder.Trim().Trim('"'), Executable);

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

        private async Task<bool> IsUsableAsync(string toolPath, CancellationToken cancellationToken)
        {
            Version version = await GetVersionAsync(toolPath, cancellationToken);

            return version != null && version >= MinimumVersion;
        }

        // null if the tool isn't there or can't run, e.g. because the .NET runtime is missing
        private async Task<Version> GetVersionAsync(string toolPath, CancellationToken cancellationToken)
        {
            if (toolPath == null)
            {
                return null;
            }

            var result = await ExecuteAsync(toolPath, VersionArguments, TimeSpan.FromSeconds(30), cancellationToken);

            if (result == null || result.ExitCode != 0)
            {
                return null;
            }

            // the version may be written to the standard error
            return ParseVersion(result.StandardError + result.StandardOutput);
        }

        /// <summary>
        /// "3.0.0-preview.15" is 3.0.0.15, a stable version has the highest revision so that it's newer than its previews.
        /// </summary>
        internal static Version ParseVersion(string text)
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

        private async Task<bool> IsSdkInstalledAsync(CancellationToken cancellationToken)
        {
            var result = await ExecuteAsync("dotnet", new[] { "--list-sdks" }, TimeSpan.FromSeconds(30), cancellationToken);

            return result != null
                && result.ExitCode == 0
                && Regex.Matches(result.StandardOutput, @"^(\d+)\.", RegexOptions.Multiline)
                    .Cast<Match>()
                    .Any(m => int.Parse(m.Groups[1].Value) >= RequiredSdkMajorVersion);
        }

        // latest version published on NuGet, previews included, null if it can't be read, e.g. when offline
        private async Task<Version> GetLatestVersionAsync(CancellationToken cancellationToken)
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
                MessageCentre.InternalErrorWriteLine($"{PackageId}: failed to check for a newer version. {ex.Message}");

                return null;
            }
        }

        private async Task<bool> InstallOrUpdateAsync(bool isUpdate, CancellationToken cancellationToken)
        {
            using TelemetryOperation telemetry = ExtensionTelemetry.StartOperation($"{PackageId}.install");

            telemetry.SetProperty("was_installed", isUpdate);

            Output(isUpdate ? $"Updating {PackageId}..." : $"Installing {PackageId}...");

            // "tool update" installs the tool when it isn't installed
            var result = await ExecuteAsync("dotnet", new[] { "tool", "update", "-g", PackageId, "--prerelease" }, TimeSpan.FromMinutes(3), cancellationToken);

            if (result != null && result.ExitCode == 0)
            {
                Output(result.StandardOutput.Trim());

                telemetry.Complete(isUpdate ? "Updated" : "Installed", true);

                return true;
            }

            if (result != null)
            {
                telemetry.SetProperty("exit_code", result.ExitCode);

                Output(result.StandardError.Trim());
            }

            telemetry.Complete(TelemetryOperation.ResultFailed);

            Output($"ERROR: failed to install/update {PackageId}. To do it manually run: {ManualInstallCommand}");

            return false;
        }

        // null if the process can't be started or doesn't finish in time
        private async Task<BufferedCommandResult> ExecuteAsync(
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
                MessageCentre.InternalErrorWriteLine($"{PackageId}: failed to run '{fileName}'. {ex.Message}");

                return null;
            }
        }

        private async Task ReportUnavailableAsync(string message, CancellationToken cancellationToken)
        {
            Output($"ERROR: {message}");
            Output($"Get the .NET {RequiredSdkMajorVersion} SDK from {SdkDownloadUrl} and, if needed, run: {ManualInstallCommand}");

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
}
