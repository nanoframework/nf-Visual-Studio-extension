//
// Copyright (c) .NET Foundation and Contributors
// Portions Copyright (c) Microsoft Corporation.  All rights reserved.
// See LICENSE file in the project root for full license information.
//

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using Microsoft;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TaskStatusCenter;
using nanoFramework.Tools.Debugger;

// the work is deliberately fire and forget, faults are reported with FileAndForget
#pragma warning disable VSSDK007

namespace nanoFramework.Tools.VisualStudio.Extension
{
    public class MessageCentre
    {
        protected static readonly Guid s_DeploymentMessagesPaneGuid = new Guid("0b6f0a52-3c1e-4d8a-9a43-6f1d2b7c5e01");
        protected static readonly Guid s_FirmwareUpdatManagerPane = new Guid("0b6f0a52-3c1e-4d8a-9a43-6f1d2b7c5e02");
        protected static readonly Guid s_VirtualDevicePane = new Guid("0b6f0a52-3c1e-4d8a-9a43-6f1d2b7c5e03");

        private static IVsOutputWindow _outputWindow;
        private static IVsOutputWindowPane _debugPane;
        private static IVsOutputWindowPane _nanoFrameworkMessagesPane;
        private static IVsOutputWindowPane _firmwareUpdatManager;
        private static IVsOutputWindowPane _virtualDevice;
        private static IVsStatusbar _statusBar;
        private static IVsTaskStatusCenterService _taskStatusCenter;
        private static string _paneName;

        private static readonly HashSet<IVsOutputWindowPane> s_activatedPanes = new HashSet<IVsOutputWindowPane>();

        private static readonly object s_progressLock = new object();
        private static int s_activeOperations;
        private static string s_progressText;
        private static string s_finalText;
        private static uint? s_progressPercent;
        private static bool s_searchingDevices;

        // only touched on the UI thread
        private static ITaskHandler s_taskHandler;
        private static TaskCompletionSource<bool> s_taskCompletion;
        private static bool s_fallbackAnimationOn;

        public static string MessageStartSearchingDevices = "[.NET nanoFramework] Start searching for devices in the background...";
        public static string MessageCompletedDevicesSearch = "[.NET nanoFramework] Devices search completed.";

        public static async System.Threading.Tasks.Task InitializeAsync(AsyncPackage package, string name)
        {
            // Switch to the UI thread before retrieving these STA services 
            // to reduce the # of thread switches needed
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();

            _outputWindow = await package.GetServiceAsync<SVsOutputWindow, IVsOutputWindow>();
            _statusBar = await package.GetServiceAsync<SVsStatusbar, IVsStatusbar>();
            _taskStatusCenter = await package.GetServiceAsync<SVsTaskStatusCenterService, IVsTaskStatusCenterService>();
            _paneName = name;

            // get VS debug pane
            Guid tempId = VSConstants.GUID_OutWindowDebugPane;
            _outputWindow.GetPane(ref tempId, out _debugPane);

            // create nanoFramework pane
            tempId = s_DeploymentMessagesPaneGuid;
            _outputWindow.CreatePane(ref tempId, _paneName, 1, 0);
            _outputWindow.GetPane(ref tempId, out _nanoFrameworkMessagesPane);

            // create firmware update manager pane
            tempId = s_FirmwareUpdatManagerPane;
            _outputWindow.CreatePane(ref tempId, ".NET nanoFramework Firmware Update Manager", 1, 0);
            _outputWindow.GetPane(ref tempId, out _firmwareUpdatManager);

            // create virtual device manager pane
            tempId = s_VirtualDevicePane;
            _outputWindow.CreatePane(ref tempId, ".NET nanoFramework Virtual Device", 1, 0);
            _outputWindow.GetPane(ref tempId, out _virtualDevice);

            OutputWelcomeMessage();
        }

        private static void OutputWelcomeMessage()
        {
            // loaded 
            OutputMessage($"** .NET nanoFramework extension v{NanoFrameworkPackage.NanoFrameworkExtensionVersion} loaded **");

            // intro messages
            OutputMessage("GitHub repo: https://github.com/nanoframework/Home");
            OutputMessage("Report issues: https://github.com/nanoframework/Home/issues");
            OutputMessage("Browse samples: https://github.com/nanoframework/samples");
            OutputMessage("Join our Discord community: https://discord.gg/gCyBu8T");
            OutputMessage("Join our Hackster.io platform: https://www.hackster.io/nanoframework");
            OutputMessage("Follow us on Twitter: https://twitter.com/nanoframework");
            OutputMessage("Follow our YouTube channel: https://www.youtube.com/c/nanoFramework");
            OutputMessage("Star our GitHub repos: https://github.com/nanoframework/Home");
            OutputMessage("Add a short review or rate the VS extension: https://marketplace.visualstudio.com/items?itemName=nanoframework.nanoFramework-VS2022-Extension");
            OutputMessage(Environment.NewLine);

            // check device watchers option
            if (NanoSettings.DeviceWatchersDisabled)
            {
                OutputMessage(Environment.NewLine);
                OutputMessage("*******************************************************************************");
                OutputMessage("** Device Watchers are DISABLED. Won't be able to connect to any nanoDevice. **");
                OutputMessage("*******************************************************************************");
                OutputMessage(Environment.NewLine);
            }
        }

        /// <summary>
        /// Write a message to Visual Studio Debug output pane.
        /// </summary>
        /// <param name="message">Message to be outputted.</param>
        public static void DebugMessage(string message)
        {
            // the Debug pane only exists once a debug session was started: look for it again until it's found
            if (_debugPane == null
                && _outputWindow != null)
            {
                ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                  {
                      await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                      if (_debugPane == null)
                      {
                          Guid debugPaneId = VSConstants.GUID_OutWindowDebugPane;
                          _outputWindow.GetPane(ref debugPaneId, out _debugPane);
                      }

                      _debugPane?.OutputStringThreadSafe(message + Environment.NewLine);
                  }).FileAndForget("nanoFramework/vs-extension/MessageCentre/6");

                return;
            }

            Message(_debugPane, message + Environment.NewLine, false);
        }

        public static void ClearDeploymentMessages()
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
              {
                  await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                  if (_nanoFrameworkMessagesPane != null)
                  {
                      _nanoFrameworkMessagesPane.Clear();

                      // a new operation starts, show the pane again
                      lock (s_activatedPanes)
                      {
                          s_activatedPanes.Remove(_nanoFrameworkMessagesPane);
                      }
                  }
              }).FileAndForget("nanoFramework/vs-extension/MessageCentre/1");
        }

        public static void DeploymentMessage(string message)
        {
            Message(_nanoFrameworkMessagesPane, message + Environment.NewLine);
        }

        public static void InternalErrorWriteLine(string message)
        {
            InternalErrorMessage(false, message, false);
        }

        public static void InternalErrorWrite(string message, bool sameLine = false)
        {
            InternalErrorMessage(false, message, -1, true, sameLine);
        }

        public static void InternalErrorWriteAndCloseMessage(string message)
        {
            // take care of closing error message
            InternalErrorMessage(false, $"{message}]{Environment.NewLine}", -1, true, true);
        }

        public static void InternalErrorMessage(bool assertion, string message, bool noNewline = false)
        {
            InternalErrorMessage(assertion, message, -1, noNewline);
        }

        private static void InternalErrorMessage(bool assertion, string message, int skipFrames, bool noNewline, bool sameLine = false)
        {
            if (!assertion && NanoSettings.ShowInternalErrors)
            {
                var outputMessage = new StringBuilder();
        
                if(!sameLine)
                {
                    // output to new line, add timestamp
                    outputMessage.Append($"{DateTime.Now:HH:mm:ss.fff}");
                }

                if (string.IsNullOrEmpty(message))
                {
                    outputMessage.Append(" Unknown Error");
                }
                else
                {
                    if (sameLine)
                    {
                        outputMessage.Append(message);
                    }
                    else
                    {
                        outputMessage.Append($" [{message}");
                    }

                    if (skipFrames >= 0)
                    {
                        StackTrace st = new StackTrace(skipFrames + 1, true);

                        outputMessage.Append($"{ st }");
                    }

                    if (!noNewline && !sameLine)
                    {
                        outputMessage.Append("]");
                    }

                    if (!noNewline)
                    {
                        outputMessage.Append(Environment.NewLine);
                    }
                }

                Message(
                    _nanoFrameworkMessagesPane,
                    outputMessage.ToString());
            }
        }

        public static void OutputMessageHandler(object sendingProcess, DataReceivedEventArgs outLine)
        {
            DebugMessage(outLine.Data);
        }

        /// <summary>
        /// Write a message to the nanoFramework output pane.
        /// </summary>
        /// <param name="message">Message to be outputted.</param>
        public static void OutputMessage(string message)
        {
            message += Environment.NewLine;

            Message(_nanoFrameworkMessagesPane, message);
        }

        /// <summary>
        /// Write a message to the firmware update output pane.
        /// </summary>
        /// <param name="message">Message to be outputted.</param>
        public static void OutputFirmwareUpdateMessage(string message)
        {
            message += Environment.NewLine;

            Message(
                _firmwareUpdatManager,
                message,
                false);
        }

        /// <summary>
        /// Write a message to the Virtual Device output pane.
        /// </summary>
        /// <param name="message">Message to be output.</param>
        public static void OutputVirtualDeviceMessage(string message)
        {
            message += Environment.NewLine;

            Message(
                _virtualDevice,
                message,
                false);
        }

        public static void ErrorMessageHandler(object sendingProcess, DataReceivedEventArgs outLine)
        {
            DebugMessage(outLine.Data);
        }

        private static void Message(
            IVsOutputWindowPane pane,
            string message,
            bool activatePane = true)
        {
            if (pane == null)
            {
                // the panes are created when the package loads, nothing to write to before that
                return;
            }

            if (message == null)
            {
                message = "[no message string provided to Message()" + new StackTrace().ToString();
            }

#pragma warning disable VSTHRD010 // OutputStringThreadSafe is safe to call from any thread
            pane.OutputStringThreadSafe(message);
#pragma warning restore VSTHRD010

            if (activatePane)
            {
                bool firstTime;

                lock (s_activatedPanes)
                {
                    firstTime = s_activatedPanes.Add(pane);
                }

                if (firstTime)
                {
                    ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                      {
                          await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                          pane.Activate();
                      }).FileAndForget("nanoFramework/vs-extension/MessageCentre/2");
                }
            }
        }

        /// <summary>
        /// Starts a progress message in the status bar. Every call has to be paired with a call to <see cref="StopProgressMessage"/>.
        /// The operations are counted: the status bar is only cleared when the last one stops.
        /// </summary>
        public static void StartProgressMessage(string message)
        {
            lock (s_progressLock)
            {
                BeginOperationLocked(message);
            }

            UpdateProgress();
        }

        // must be called holding s_progressLock
        private static void BeginOperationLocked(string message)
        {
            s_activeOperations++;
            s_progressText = message;
            s_progressPercent = null;
            s_finalText = null;
        }

        // must be called holding s_progressLock
        private static void EndOperationLocked(string message)
        {
            if (s_activeOperations > 0)
            {
                s_activeOperations--;
            }

            if (s_activeOperations == 0)
            {
                s_progressText = null;
                s_progressPercent = null;
                s_finalText = message;
            }
        }

        /// <summary>
        /// Changes the text of the progress message of the operation in progress, without starting another one.
        /// </summary>
        public static void UpdateProgressMessage(string message)
        {
            lock (s_progressLock)
            {
                s_progressText = message;
                s_progressPercent = null;
            }

            UpdateProgress();
        }

        /// <summary>
        /// Starts the "searching for devices" progress message. Call it BEFORE asking for a scan, the enumeration can complete before the call returns.
        /// There's one device search at a time: starting it while it's on changes nothing, and
        /// <see cref="StopDeviceSearch"/> (enumeration completed, scan failed or watchers stopped) ends it.
        /// </summary>
        public static void StartDeviceSearch()
        {
            bool start;

            // the flag and the operation count change together, so a stop can't land in between
            lock (s_progressLock)
            {
                start = !s_searchingDevices;

                if (start)
                {
                    s_searchingDevices = true;

                    BeginOperationLocked(MessageStartSearchingDevices);
                }
            }

            if (start)
            {
                UpdateProgress();
            }
        }

        /// <summary>
        /// Ends the "searching for devices" progress message, if it's on.
        /// </summary>
        public static void StopDeviceSearch()
        {
            bool stop;

            lock (s_progressLock)
            {
                stop = s_searchingDevices;

                if (stop)
                {
                    s_searchingDevices = false;

                    EndOperationLocked(null);
                }
            }

            if (stop)
            {
                UpdateProgress();
            }
        }

        /// <summary>
        /// Updates the progress of the current operation, with a percentage.
        /// If no operation is running it's ignored: <see cref="Progress{T}"/> reports arrive asynchronously and can come after the operation ended,
        /// and a report can't start an operation that nothing would stop.
        /// </summary>
        public static void StartMessageWithProgress(MessageWithProgress message)
        {
            lock (s_progressLock)
            {
                if (s_activeOperations == 0)
                {
                    return;
                }

                s_progressText = message.Message;
                s_progressPercent = message.Total > 0
                    ? (uint)Math.Min(100UL, (ulong)message.Current * 100UL / message.Total)
                    : (uint?)null;
                s_finalText = null;
            }

            UpdateProgress();
        }

        /// <summary>
        /// Ends a progress message started with <see cref="StartProgressMessage"/>. Extra calls are harmless.
        /// </summary>
        /// <param name="message">Text left in the status bar when this was the last operation running. Cleared if empty.</param>
        public static void StopProgressMessage(string message = null)
        {
            lock (s_progressLock)
            {
                EndOperationLocked(message);
            }

            UpdateProgress();
        }

        /// <summary>
        /// Ends every operation in progress and clears the status bar.
        /// </summary>
        public static void ResetProgressMessage()
        {
            lock (s_progressLock)
            {
                s_activeOperations = 0;
                s_searchingDevices = false;
                s_progressText = null;
                s_progressPercent = null;
                s_finalText = null;
            }

            UpdateProgress();
        }

        // the status bar follows the state above, whatever the order the UI thread gets the updates in
        private static void UpdateProgress()
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(UpdateProgressOnMainThreadAsync)
                .FileAndForget("nanoFramework/vs-extension/MessageCentre/3");
        }

        // switching to the UI thread first keeps the main thread requirement from leaking to the callers
        private static async System.Threading.Tasks.Task UpdateProgressOnMainThreadAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            bool active;
            string text;
            uint? percent;
            string finalText;

            lock (s_progressLock)
            {
                active = s_activeOperations > 0;
                text = s_progressText;
                percent = s_progressPercent;
                finalText = s_finalText;
            }

            if (active)
            {
                ShowProgress(text, percent);
            }
            else
            {
                HideProgress(finalText);
            }
        }

        private static void ShowProgress(string text, uint? percent)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (_taskStatusCenter != null)
            {
                if (s_taskHandler == null)
                {
                    s_taskCompletion = new TaskCompletionSource<bool>();

                    s_taskHandler = _taskStatusCenter.PreRegister(
                        new TaskHandlerOptions
                        {
                            Title = ".NET nanoFramework",
                            ActionsAfterCompletion = CompletionActions.None,
                        },
                        new TaskProgressData
                        {
                            CanBeCanceled = false,
                        });

                    s_taskHandler.RegisterTask(s_taskCompletion.Task);
                }

                s_taskHandler.Progress.Report(
                    new TaskProgressData
                    {
                        ProgressText = text,
                        PercentComplete = percent.HasValue ? (int?)percent.Value : null,
                        CanBeCanceled = false,
                    });
            }
            else if (_statusBar != null
                     && !s_fallbackAnimationOn)
            {
                object icon = (short)Microsoft.VisualStudio.Shell.Interop.Constants.SBAI_General;

                _statusBar.Animation(1, ref icon);

                s_fallbackAnimationOn = true;
            }

            _statusBar?.SetText(text ?? string.Empty);
        }

        private static void HideProgress(string finalText)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (s_taskHandler != null)
            {
                s_taskHandler.Progress.Report(
                    new TaskProgressData
                    {
                        ProgressText = string.Empty,
                        PercentComplete = 100,
                        CanBeCanceled = false,
                    });

                s_taskCompletion?.TrySetResult(true);

                s_taskHandler = null;
                s_taskCompletion = null;
            }

            if (_statusBar != null)
            {
                if (s_fallbackAnimationOn)
                {
                    object icon = (short)Microsoft.VisualStudio.Shell.Interop.Constants.SBAI_General;

                    _statusBar.Animation(0, ref icon);

                    s_fallbackAnimationOn = false;
                }

                _statusBar.IsFrozen(out int frozen);

                if (frozen != 0)
                {
                    _statusBar.FreezeOutput(0);
                }

                if (string.IsNullOrEmpty(finalText))
                {
                    _statusBar.Clear();
                }
                else
                {
                    _statusBar.SetText(finalText);
                }
            }
        }
    }
}
