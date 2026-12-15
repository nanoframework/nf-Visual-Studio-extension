// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.VisualStudio.ProjectSystem;
using Microsoft.VisualStudio.ProjectSystem.Build;
using Microsoft.VisualStudio.Shell;
using nanoFramework.Tools.Debugger;
using nanoFramework.Tools.Debugger.Compatibility;
using nanoFramework.Tools.Debugger.Extensions;
using nanoFramework.Tools.Debugger.NFDevice;
using nanoFramework.Tools.Debugger.WireProtocol;
using nanoFramework.Tools.VisualStudio.Extension.ToolWindow.ViewModel;
using Task = System.Threading.Tasks.Task;

namespace nanoFramework.Tools.VisualStudio.Extension
{
    [Export(typeof(IDeployProvider))]
    [AppliesTo(NanoCSharpProjectUnconfigured.UniqueCapability)]
    internal class DeployProvider : IDeployProvider
    {
        private const int ExclusiveAccessTimeout = 3000;

        private static Package _package;

        private static string _informationalVersionAttributeStore;

        private static string ExtensionInformationalVersion
        {
            get
            {
                if (_informationalVersionAttributeStore == null)
                {
                    // get details about assembly
                    _informationalVersionAttributeStore = (Attribute.GetCustomAttribute(
                        System.Reflection.Assembly.GetExecutingAssembly(),
                        typeof(AssemblyInformationalVersionAttribute))
                        as AssemblyInformationalVersionAttribute).InformationalVersion;
                }

                return _informationalVersionAttributeStore;
            }
        }

        /// <summary>
        /// Gets the service provider from the owner package.
        /// </summary>
        private IServiceProvider ServiceProvider { get { return _package; } }

        INanoDeviceCommService NanoDeviceCommService { get { return ServiceProvider.GetService(typeof(NanoDeviceCommService)) as INanoDeviceCommService; } }

        /// <summary>
        /// Provides access to the project's properties.
        /// </summary>
        [Import]
        private ProjectProperties Properties { get; set; }

        [Import]
        IProjectService ProjectService { get; set; }

        [Import]
        UnconfiguredProject UnconfiguredProject { get; set; }

        [Import]
        ConfiguredProject ConfiguredProject { get; set; }

        public static void Initialize(AsyncPackage package)
        {
            _package = package;
        }

        // Signs the binary with all the assemblies to deploy and writes it to the deployment slot of the device,
        // which is equivalent to deploying the assemblies one by one.
        private static async Task DeploySignedImageAsync(
            NanoDeviceBase device,
            List<DeploymentAssembly> peCollection,
            List<byte[]> assemblies,
            string startupPeVersion,
            TextWriter outputPaneWriter,
            IProgress<MessageWithProgress> progressIndicator,
            IProgress<string> logProgressIndicator,
            TelemetryOperation telemetry,
            CancellationToken cancellationToken)
        {
            string keyPath = NanoSettings.SigningKeyPath.Trim().Trim('"');

            if (!File.Exists(keyPath))
            {
                throw telemetry.CompleteWith("SigningKeyNotFound", new DeploymentException($"Couldn't find the signing key '{keyPath}'. Check the signing key in Tools > Options > .NET nanoFramework > Signing."));
            }

            Engine engine = device.DebugEngine;

            if (engine.McubootHeaderSize == 0)
            {
                throw telemetry.CompleteWith("NoHeaderSize", new DeploymentException("The device doesn't report the size of the MCUboot image header, can't sign the image."));
            }

            // the deployment region of the device
            List<DeploymentBlock> blocks = engine.FlashSectorMap
                .Where(s => (s.Flags & Commands.Monitor_FlashSectorMap.c_MEMORY_USAGE_MASK) == Commands.Monitor_FlashSectorMap.c_MEMORY_USAGE_DEPLOYMENT)
                .Select(s => s.ToDeploymentSector())
                .ToList()
                .ToDeploymentBlockList();

            uint slotSize = (uint)blocks.Sum(b => b.Size);
            int writeAlignment = Math.Max(4, blocks.Count == 0 ? 0 : blocks.Max(b => b.ProgramAligment));

            // the version of the application: major.minor.revision+build
            Version version = Version.TryParse(startupPeVersion, out Version parsed) ? parsed : new Version(0, 0, 0, 0);
            string imageVersion = $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}+{Math.Max(version.Revision, 0)}";

            // the signer works on a private copy of what is going to be deployed
            string workDir = Path.Combine(Path.GetTempPath(), "nanoFramework-" + Guid.NewGuid().ToString("N"));
            string binPath = Path.Combine(workDir, "deployment.bin");
            string signedPath = Path.Combine(workDir, "deployment.mcuboot.bin");

            try
            {
                Directory.CreateDirectory(workDir);

                using (FileStream bin = File.Create(binPath))
                {
                    foreach (byte[] assembly in assemblies)
                    {
                        bin.Write(assembly, 0, assembly.Length);
                    }
                }

                await outputPaneWriter.WriteLineAsync($"Signing the assemblies with {Path.GetFileName(keyPath)}...");

                var signOutput = new List<string>();

                int? exitCode = await McusignService.SignAsync(
                    binPath,
                    signedPath,
                    keyPath,
                    imageVersion,
                    engine.McubootHeaderSize,
                    slotSize,
                    writeAlignment,
                    line => { lock (signOutput) { signOutput.Add(line); } },
                    cancellationToken);

                string[] lines;

                lock (signOutput)
                {
                    lines = signOutput.ToArray();
                }

                foreach (string line in lines)
                {
                    await outputPaneWriter.WriteLineAsync(line);
                }

                if (exitCode is null)
                {
                    throw telemetry.CompleteWith("SignerNotAvailable", new DeploymentException("Can't sign the image, the mcusign tool isn't available. See the output window for details."));
                }

                if (exitCode != 0)
                {
                    telemetry.SetProperty("sign_exit_code", exitCode.Value);

                    throw telemetry.CompleteWith("SignFailed", new DeploymentException($"Signing the image failed (mcusign exit code {exitCode}). See the output window for details."));
                }

                byte[] signedImage = File.ReadAllBytes(signedPath);

                await outputPaneWriter.WriteLineAsync($"Deploying {peCollection.Count:N0} assemblies to device as a signed image... Total size in bytes is {signedImage.Length}.");

                MessageCentre.InternalErrorWriteLine($"Deploying {peCollection.Count:N0} assemblies to device as a signed image");

                telemetry
                    .SetProperty("assembly_count", peCollection.Count)
                    .SetProperty("total_size_kb", (signedImage.Length + 1023) / 1024);

                cancellationToken.ThrowIfCancellationRequested();

                await Task.Run(async delegate
                {
                    if (!WriteSignedImage(engine, signedImage, progressIndicator, logProgressIndicator, cancellationToken))
                    {
                        // if the first attempt fails, give it another try
                        telemetry.SetProperty("retried", true);

                        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);

                        MessageCentre.InternalErrorWriteLine("Trying again to deploying the signed image");

                        if (!WriteSignedImage(engine, signedImage, progressIndicator, logProgressIndicator, cancellationToken))
                        {
                            MessageCentre.InternalErrorWriteLine("*** ERROR: deployment failed ***");

                            throw telemetry.CompleteWith("DeployFailed", new DeploymentException("Deploy failed."));
                        }
                    }
                });
            }
            finally
            {
                try
                {
                    Directory.Delete(workDir, true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    MessageCentre.InternalErrorWriteLine($"Couldn't delete the temporary folder '{workDir}': {ex.Message}");
                }
            }
        }

        private static bool WriteSignedImage(
            Engine engine,
            byte[] signedImage,
            IProgress<MessageWithProgress> progressIndicator,
            IProgress<string> logProgressIndicator,
            CancellationToken cancellationToken)
        {
            var executionState = engine.GetExecutionMode();

            if (executionState == Commands.DebuggingExecutionChangeConditions.State.Unknown)
            {
                logProgressIndicator.Report("*** ERROR: failed to get device execution state, aborting deployment ***");

                return false;
            }

            // the execution has to be stopped to write the deployment image
            if (!executionState.IsDeviceInStoppedState()
                && !engine.PauseExecution())
            {
                logProgressIndicator.Report("*** ERROR: failed to pause execution in device, aborting deployment ***");

                return false;
            }

            // last chance to stop before the slot is erased and written
            cancellationToken.ThrowIfCancellationRequested();

            // the primary slot: no swap, the image is used by the device as soon as the CLR is restarted
            MonitorImageErrorCode result = engine.WriteImage(
                (byte)MonitorImageIndex.Deployment,
                (byte)MonitorImageSlot.Primary,
                signedImage,
                progressIndicator,
                logProgressIndicator);

            if (result != MonitorImageErrorCode.Success)
            {
                logProgressIndicator.Report($"*** ERROR deploying the signed image to the device: {result} ***");

                return false;
            }

            return true;
        }

        public async Task DeployAsync(CancellationToken cancellationToken, TextWriter outputPaneWriter)
        {
            List<byte[]> assemblies = new List<byte[]>();
            string targetFlashDumpFileName = "";

            await Task.Yield();

            // output information about assembly running this to help debugging
            MessageCentre.InternalErrorWriteLine($"Starting deployment transaction from v{ExtensionInformationalVersion}");

            //... we need to access the project name using reflection (step by step)
            // get type for ConfiguredProject
            var projSystemType = ConfiguredProject.GetType();

            // get private property MSBuildProject
            var buildProject = projSystemType.GetTypeInfo().GetDeclaredProperty("MSBuildProject");

            // get value of MSBuildProject property from ConfiguredProject object
            // this result is of type Microsoft.Build.Evaluation.Project
            var projectResult = await ((System.Threading.Tasks.Task<Microsoft.Build.Evaluation.Project>)buildProject.GetValue(Properties.ConfiguredProject));

            // All the files that needs potentially to be deployed to the internal storage
            var contents = projectResult.Items.Where(m => m.ItemType == "Content" && m.Metadata.Any(t => t.Name == "CopyToOutputDirectory" && t.EvaluatedValue != "Never"));

            if (!string.Equals(projectResult.Properties.First(p => p.Name == "OutputType").EvaluatedValue, "Exe", StringComparison.InvariantCultureIgnoreCase))
            {
                // This is not an executable project, it must be a referenced assembly

                MessageCentre.InternalErrorWriteLine($"Skipping deploy of project '{projectResult.FullPath}' because it is not an executable project.");

                return;
            }

            using TelemetryOperation telemetry = ExtensionTelemetry.StartOperation("deploy");

            var deviceExplorer = NanoFrameworkPackage.DeviceExplorerViewModel;

            // deploy to the device selected in Device Explorer, same as the debug launcher
            // capture it once so a selection change during deployment can't swap or null it
            NanoDeviceBase device = deviceExplorer.SelectedDevice;

            // just in case....
            if (device == null)
            {
                // can't debug
                // throw exception to signal deployment failure
#pragma warning disable S112 // OK to use Exception here
                throw telemetry.CompleteWith("NoDevice", new Exception("There is no device selected. Please select a device in Device Explorer tool window."));
#pragma warning restore S112 // General exceptions should never be thrown
            }

            telemetry
                .SetProperties(ExtensionTelemetry.DeviceProperties(device))
                .SetProperty("deployment_image", NanoSettings.GenerateDeploymentImage)
                .SetProperty("content_files", contents.Count());

            // user feedback
            await outputPaneWriter.WriteLineAsync($"Getting things ready to deploy assemblies to .NET nanoFramework device: {device.Description}.");

            bool needsToCloseMessageOutput = false;
            string stageDir = null;

            // Get exclusive access to the device, but don't wait forever
            MessageCentre.InternalErrorWriteLine("Try to get exclusive access to the nanoDevice");

            using var exclusiveAccess = GlobalExclusiveDeviceAccess.TryGet(device, ExclusiveAccessTimeout)
                ?? throw telemetry.CompleteWith("NoExclusiveAccess", new DeploymentException($"Couldn't access the device {device.Description}, it is used by another application!"));

            MessageCentre.StartProgressMessage($"Deploying to {device.Description}...");

            try
            {
                MessageCentre.InternalErrorWriteLine("Starting debug engine on nanoDevice");

                // check if debugger engine exists
                if (device.DebugEngine == null)
                {
                    device.CreateDebugEngine();
                }

                await Task.Yield();

                var logProgressIndicator = new Progress<string>(MessageCentre.InternalErrorWriteLine);
                var progressIndicator = new Progress<MessageWithProgress>((m) => MessageCentre.StartMessageWithProgress(m));

                MessageCentre.InternalErrorWrite("Connecting to debugger engine...");
                needsToCloseMessageOutput = true;

                // if this is a virtual device, serial or network, ping to check if it's responsive
                // this will happen in case the virtual device setting is ON
                if (NanoSettings.VirtualDeviceEnabled
                    && (device.Description.StartsWith("Virtual nanoDevice @ COM") || device.Description.StartsWith("Virtual nanoDevice @ tcpip://"))
                    && NetworkDeviceAuthentication.Run(device, () => device.Ping()) != Debugger.WireProtocol.ConnectionSource.nanoCLR)
                {
                    // doesn't seem to be... better try to launch it
                    await NanoFrameworkPackage.VirtualDeviceService.StartVirtualDeviceAsync(false, "deploy");
                }

                // connect to the device
                if (NetworkDeviceAuthentication.Run(device, () => device.DebugEngine.Connect(false, true)))
                {
                    needsToCloseMessageOutput = false;

                    MessageCentre.InternalErrorWriteAndCloseMessage("OK");

                    // do we have to generate a deployment image?
                    if (NanoSettings.GenerateDeploymentImage)
                    {
                        await Task.Run(async delegate
                        {
                            targetFlashDumpFileName = await DeploymentImageGenerator.RunPreparationStepsToGenerateDeploymentImageAsync(device, Properties.ConfiguredProject, outputPaneWriter);
                        });
                    }

                    //////////////////////////////////////////////////////////
                    // sanity check for devices without native assemblies ?!?!
                    if (device.DeviceInfo.NativeAssemblies.Count == 0)
                    {
                        MessageCentre.InternalErrorWriteLine("*** ERROR: device reporting no assemblies loaded. This can not happen. Sanity check failed ***");

                        // there are no assemblies deployed?!
                        throw telemetry.CompleteWith("MissingNativeAssembly", new DeploymentException($"Couldn't find any native assemblies deployed in {device.Description}! If the situation persists reboot the device."));
                    }

                    // For a known project output assembly path, this shall contain the corresponding
                    // ConfiguredProject:
                    Dictionary<string, ConfiguredProject> configuredProjectsByOutputAssemblyPath =
                        new Dictionary<string, ConfiguredProject>();

                    // For a known ConfiguredProject, this shall contain the corresponding project output assembly
                    // path:
                    Dictionary<ConfiguredProject, string> outputAssemblyPathsByConfiguredProject =
                        new Dictionary<ConfiguredProject, string>();

                    // Fill these two dictionaries for all projects contained in the solution
                    // (whether they belong to the deployment or not):
                    await ReferenceCrawler.CollectProjectsAndOutputAssemblyPathsAsync(
                        ProjectService,
                        configuredProjectsByOutputAssemblyPath,
                        outputAssemblyPathsByConfiguredProject);

                    // This HashSet shall contain a list of full paths to all assemblies to be deployed, including
                    // the compiled output assemblies of our solution's project and also all assemblies such as
                    // NuGet packages referenced by those projects.
                    // The HashSet will take care of only containing any string once even if added multiple times.
                    // However, this is dependent on getting all paths always in the same casing.
                    // Be aware that on file systems which ignore casing, we would end up having assemblies added
                    // more than once here if the GetFullPathAsync() methods used below should not always reliably
                    // return the path to the same assembly in the same casing.
                    HashSet<string> assemblyPathsToDeploy = new HashSet<string>();

                    // Starting with the StartUp project, collect all assemblies to be deployed.
                    // This will only add assemblies of projects which are actually referenced directly or
                    // indirectly by the StartUp project. Any project in the solution which is not referenced
                    // directly or indirectly by the StartUp project will not be included in the list of assemblies
                    // to be deployed.
                    await ReferenceCrawler.CollectAssembliesToDeployAsync(
                        configuredProjectsByOutputAssemblyPath,
                        outputAssemblyPathsByConfiguredProject,
                        assemblyPathsToDeploy,
                        Properties.ConfiguredProject);

                    // build a list with the PE file corresponding to each DLL, referenced DLL and EXE
                    List<DeploymentAssembly> assemblyList = new List<DeploymentAssembly>();

                    stageDir = Path.Combine(Path.GetTempPath(), "nanoFramework-" + Guid.NewGuid().ToString("N"));

                    string startupPePath = Path.ChangeExtension(
                        projectResult.Properties.First(p => p.Name == "TargetPath").EvaluatedValue,
                        ".pe");
                    string startupPeVersion = null;
                    int stageIndex = 0;

                    foreach (string assemblyPath in assemblyPathsToDeploy)
                    {
                        string sourcePePath = Path.ChangeExtension(assemblyPath, ".pe");
                        string stageSubDir = Path.Combine(stageDir, (stageIndex++).ToString());
                        string pePath = Path.Combine(stageSubDir, Path.GetFileName(sourcePePath));

                        try
                        {
                            Directory.CreateDirectory(stageSubDir);
                            File.Copy(sourcePePath, pePath, true);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            MessageCentre.InternalErrorWriteLine($"*** ERROR: {ex.Message} ***");

                            throw telemetry.CompleteWith("BadPe", new DeploymentException($"Deploy failed. Couldn't read '{sourcePePath}'. Please rebuild the solution."));
                        }

                        // read the assembly version from the PE header
                        PeAssemblyInfo peAssembly;

                        try
                        {
                            peAssembly = PeFileReader.ReadFile(pePath)[0];
                        }
                        catch (InvalidDataException ex)
                        {
                            MessageCentre.InternalErrorWriteLine($"*** ERROR: {ex.Message} ***");

                            throw telemetry.CompleteWith("BadPe", new DeploymentException($"Deploy failed. {ex.Message} Please rebuild the solution."));
                        }

                        assemblyList.Add(new DeploymentAssembly(pePath, peAssembly.Version.ToString(4)));

                        if (string.Equals(sourcePePath, startupPePath, StringComparison.OrdinalIgnoreCase))
                        {
                            startupPeVersion = peAssembly.Version.ToString(4);
                        }
                    }

                    // if there are referenced projects, the assembly list contains repeated assemblies so need to use Linq Distinct()
                    // an IEqualityComparer is required implementing the proper comparison
                    List<DeploymentAssembly> peCollection = assemblyList.Distinct(new DeploymentAssemblyDistinctEquality()).ToList();

                    await Task.Yield();

                    // check that the device firmware has the native assemblies required by the PEs to deploy
                    // and that all the assembly references can be resolved with the PEs to deploy
                    // (the PE format required is the one reported by the device firmware)
                    CompatibilityCheckResult compatibility = DeploymentCompatibility.Check(
                        peCollection.Select(a => a.Path),
                        device);

                    if (!compatibility.IsCompatible)
                    {
                        foreach (CompatibilityIssue issue in compatibility.Issues)
                        {
                            MessageCentre.InternalErrorWriteLine(issue.Description);
                        }

                        // can't deploy
                        throw telemetry.CompleteWith("Incompatible", new DeploymentException(compatibility.FormatMessage()));
                    }

                    await Task.Yield();

                    bool deploySigned = false;

                    if (NanoSettings.DeploySignedBinary)
                    {
                        if (string.IsNullOrWhiteSpace(NanoSettings.SigningKeyPath))
                        {
                            await outputPaneWriter.WriteLineAsync("Deploy signed binary is on but there is no signing key set in the options. Deploying without signing.");
                        }
                        else if (!device.DebugEngine.HasMCUboot)
                        {
                            await outputPaneWriter.WriteLineAsync("Deploy signed binary is on but the device doesn't use MCUboot. Deploying without signing.");
                        }
                        else
                        {
                            deploySigned = true;
                        }
                    }

                    telemetry.SetProperty("signed", deploySigned);

                    // Keep track of total assembly size
                    long totalSizeOfAssemblies = 0;

                    MessageCentre.InternalErrorWriteLine($"Assemblies to deploy:");

                    foreach (DeploymentAssembly peItem in peCollection)
                    {
                        // append to the deploy blob the assembly
                        using (FileStream fs = File.Open(peItem.Path, FileMode.Open, FileAccess.Read))
                        {
                            long length = (fs.Length + 3) / 4 * 4;

                            await outputPaneWriter.WriteLineAsync($"Adding {Path.GetFileNameWithoutExtension(peItem.Path)} v{peItem.Version} ({length} bytes) to deployment bundle");
                            MessageCentre.InternalErrorWriteLine($"Assembly: {Path.GetFileNameWithoutExtension(peItem.Path)} v{peItem.Version} ({length} bytes)");

                            byte[] buffer = new byte[length];

                            await Task.Yield();

                            await fs.ReadAsync(buffer, 0, (int)fs.Length);
                            assemblies.Add(buffer);

                            // Increment totalizer
                            totalSizeOfAssemblies += length;
                        }
                    }

                    if (deploySigned)
                    {
                        await DeploySignedImageAsync(device, peCollection, assemblies, startupPeVersion ?? "0.0.0.0", outputPaneWriter, progressIndicator, logProgressIndicator, telemetry, cancellationToken);
                    }
                    else
                    {
                        await outputPaneWriter.WriteLineAsync($"Deploying {peCollection.Count:N0} assemblies to device... Total size in bytes is {totalSizeOfAssemblies}.");

                        telemetry
                            .SetProperty("assembly_count", peCollection.Count)
                            .SetProperty("total_size_kb", (totalSizeOfAssemblies + 1023) / 1024);

                        MessageCentre.InternalErrorWriteLine($"Deploying {peCollection.Count:N0} assemblies to device");

                        // need to keep a copy of the deployment blob for the second attempt (if needed)
                        var assemblyCopy = new List<byte[]>(assemblies);

                        await Task.Yield();

                        await Task.Run(async delegate
                        {
                            // no need to reboot device
                            if (!device.DebugEngine.DeploymentExecute(
                                assemblyCopy,
                                false,
                                false,
                                progressIndicator,
                                logProgressIndicator))
                            {
                                // if the first attempt fails, give it another try
                                telemetry.SetProperty("retried", true);

                                // wait before next pass
                                await Task.Delay(TimeSpan.FromSeconds(1));

                                await Task.Yield();

                                MessageCentre.InternalErrorWriteLine("Trying again to deploying assemblies");

                                // !! need to use the deployment blob copy
                                assemblyCopy = new List<byte[]>(assemblies);

                                // can't skip erase
                                // no need to reboot device
                                if (!device.DebugEngine.DeploymentExecute(
                                    assemblyCopy,
                                    false,
                                    false,
                                    progressIndicator,
                                    logProgressIndicator))
                                {
                                    MessageCentre.InternalErrorWriteLine("*** ERROR: deployment failed ***");

                                    // throw exception to signal deployment failure
                                    throw telemetry.CompleteWith("DeployFailed", new DeploymentException("Deploy failed."));
                                }
                            }
                        });
                    }

                    await Task.Yield();

                    // do we have to generate a deployment image?
                    if (NanoSettings.GenerateDeploymentImage && deploySigned)
                    {
                        await outputPaneWriter.WriteLineAsync("The deployment image can't be generated for a signed deployment, skipping it.");
                    }
                    else if (NanoSettings.GenerateDeploymentImage)
                    {
                        await Task.Run(async delegate
                        {
                            await DeploymentImageGenerator.GenerateDeploymentImageAsync(device, targetFlashDumpFileName, assemblies, Properties.ConfiguredProject, outputPaneWriter);
                        });
                    }

                    // deployment successful
                    await outputPaneWriter.WriteLineAsync("Deployment successful!");

                    int failedContentFiles = 0;

                    // Now deploying to the internal storage if any
                    if (contents.Any())
                    {
                        await outputPaneWriter.WriteLineAsync($"Deploying {contents.Count()} content files to internal storage");
                        MessageCentre.InternalErrorWriteLine("Deploying content files to internal storage");
                        foreach (var file in contents)
                        {
                            string fileName;
                            var storPath = file.Metadata.Where(m => m.Name == "NF_StoragePath");
                            if (storPath.Any())
                            {
                                fileName = storPath.FirstOrDefault().EvaluatedValue;
                            }
                            else
                            {
                                // Default is internal storage
                                fileName = "I:\\" + file.EvaluatedInclude;
                            }

                            await outputPaneWriter.WriteLineAsync($"{file.EvaluatedInclude} deploying to {fileName}.");
                            MessageCentre.InternalErrorWriteLine($"{file.EvaluatedInclude} deploying to {fileName}.");

                            // Find the file where the exe is. There is an exe because otherwise, we won't be here with a simple DLL
                            var fileAssemblyPath = projectResult.Properties.Where(m => m.Name == "TargetPath").First().EvaluatedValue;
                            var contentFileName = Path.Combine(fileAssemblyPath.Substring(0, fileAssemblyPath.LastIndexOf(Path.DirectorySeparatorChar)), file.EvaluatedInclude);

                            // Deploying the file
                            var ret = device.DebugEngine.AddStorageFile(fileName, File.ReadAllBytes(contentFileName));
                            if (ret == Debugger.WireProtocol.StorageOperationErrorCode.NoError)
                            {
                                await outputPaneWriter.WriteLineAsync($"{file.EvaluatedInclude} deployed sucessfully.");
                                MessageCentre.InternalErrorWriteLine($"{file.EvaluatedInclude} deployed sucessfully.");
                            }
                            else
                            {
                                await outputPaneWriter.WriteLineAsync($"{file.EvaluatedInclude} deployment error.");
                                MessageCentre.InternalErrorWriteLine($"{file.EvaluatedInclude} deployment error.");

                                failedContentFiles++;
                            }
                        }
                    }

                    // reset the hash for the connected device so the deployment information can be refreshed
                    deviceExplorer.LastDeviceConnectedHash = 0;
                    DeviceOperations.InvalidateCapabilities(device);

                    if (failedContentFiles > 0)
                    {
                        telemetry
                            .SetProperty("content_files_failed", failedContentFiles)
                            .Complete("ContentFilesFailed", false);
                    }
                    else
                    {
                        telemetry.Complete(TelemetryOperation.ResultOk);
                    }
                }
                else
                {
                    MessageCentre.InternalErrorWriteAndCloseMessage("");
                    MessageCentre.InternalErrorWriteLine("*** ERROR: failing to connect to device ***");

                    // throw exception to signal deployment failure
                    throw telemetry.CompleteWith("NotConnecting", new DeploymentException($"{device.Description} is not responding. Please retry the deployment. If the situation persists reboot the device."));
                }
            }
            catch (DeploymentException)
            {
                // this exception is used to flag a failed deployment to VS, no need to show anything about the exception here
                throw;
            }
            catch (OperationCanceledException)
            {
                // cancelled by the user, nothing to report
                throw;
            }
            catch (DeviceAuthenticationFailedException)
            {
                if (needsToCloseMessageOutput)
                {
                    MessageCentre.InternalErrorWriteAndCloseMessage("");
                }

                MessageCentre.InternalErrorWriteLine("*** ERROR: the device didn't accept the authentication token ***");

                throw telemetry.CompleteWith("AuthenticationFailed", new DeploymentException($"{device.Description} requires an authentication token that is missing or wrong. Select the device in Device Explorer, enter the right token and retry the deployment."));
            }
            catch (Exception ex)
            {
                telemetry.Fail(ex, "deploy");

                if (needsToCloseMessageOutput)
                {
                    MessageCentre.InternalErrorWriteAndCloseMessage("");
                }

                MessageCentre.InternalErrorWriteLine($"Unhandled exception with deployment provider:" +
                    $"{Environment.NewLine} {ex.Message} " +
                    $"{Environment.NewLine} {ex.InnerException} " +
                    $"{Environment.NewLine} {ex.StackTrace}");

#pragma warning disable S112 // OK to throw exception here to properly report back to the UI
                throw new Exception("Unexpected error. Please retry the deployment. If the situation persists reboot the device.");
#pragma warning restore S112 // General exceptions should never be thrown
            }
            finally
            {
                if (stageDir != null)
                {
                    try
                    {
                        Directory.Delete(stageDir, true);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        MessageCentre.InternalErrorWriteLine($"Couldn't delete the temporary folder '{stageDir}': {ex.Message}");
                    }
                }

                device.DebugEngine?.Stop();

                MessageCentre.StopProgressMessage();
            }
        }

        public bool IsDeploySupported
        {
            get
            {
                return true;
            }
        }

        public void Commit()
        {
            // required by the SDK
        }

        public void Rollback()
        {
            // required by the SDK
        }
    }
}
