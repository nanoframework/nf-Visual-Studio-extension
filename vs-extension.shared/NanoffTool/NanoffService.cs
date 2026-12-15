//
// Copyright (c) .NET Foundation and Contributors
// See LICENSE file in the project root for full license information.
//

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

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
        /// The revision is the preview number, see <see cref="DotnetTool.ParseVersion"/>.
        /// </remarks>
        internal static readonly Version MinimumVersion = new Version(3, 0, 0, 15);

        // ExitCodes.E6002 @ nanoff
        private const int ExitCodeDeviceInUse = 6002;

        private static readonly DotnetTool s_tool = new DotnetTool(
            "nanoff",
            MinimumVersion,
            new[] { "--version", "--suppressnanoffversioncheck" },
            MessageCentre.OutputFirmwareUpdateMessage);

        /// <summary>
        /// Makes sure that nanoff can be run, installing or updating it if needed. Problems are reported to the user.
        /// </summary>
        /// <returns><see langword="true"/> if nanoff can be run.</returns>
        public static Task<bool> EnsureAvailableAsync(CancellationToken cancellationToken = default) => s_tool.EnsureAvailableAsync(cancellationToken);

        /// <summary>
        /// Runs a nanoff command, writing its output to the firmware update output pane.
        /// </summary>
        /// <param name="arguments">The arguments of the command, one item each, without quoting.</param>
        /// <param name="cancellationToken">Cancels the command, which kills the nanoff process.</param>
        /// <returns>The result of the command, or <see langword="null"/> if nanoff isn't available.</returns>
        public static async Task<NanoffResult> RunAsync(IEnumerable<string> arguments, CancellationToken cancellationToken = default)
        {
            int? exitCode = await s_tool.RunAsync(
                arguments.Concat(new[] { "--suppressnanoffversioncheck" }),
                MessageCentre.OutputFirmwareUpdateMessage,
                cancellationToken);

            return exitCode is int code ? new NanoffResult(code, code == ExitCodeDeviceInUse) : null;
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
