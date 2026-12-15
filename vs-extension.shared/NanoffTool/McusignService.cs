//
// Copyright (c) .NET Foundation and Contributors
// See LICENSE file in the project root for full license information.
//

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace nanoFramework.Tools.VisualStudio.Extension
{
    /// <summary>
    /// Runs the mcusign .NET tool (MCUboot image signer), installing or updating it first if needed.
    /// </summary>
    internal static class McusignService
    {
        /// <summary>
        /// Oldest mcusign version that the extension works with: 1.0.9.
        /// </summary>
        /// <remarks>
        /// The revision is the preview number, see <see cref="DotnetTool.ParseVersion"/>.
        /// </remarks>
        internal static readonly Version MinimumVersion = new Version(1, 0, 9, int.MaxValue);

        private static readonly DotnetTool s_tool = new DotnetTool(
            "mcusign",
            MinimumVersion,
            new[] { "version" },
            MessageCentre.OutputMessage);

        /// <summary>
        /// Makes sure that mcusign can be run, installing or updating it if needed. Problems are reported to the user.
        /// </summary>
        /// <returns><see langword="true"/> if mcusign can be run.</returns>
        public static Task<bool> EnsureAvailableAsync(CancellationToken cancellationToken = default) => s_tool.EnsureAvailableAsync(cancellationToken);

        /// <summary>
        /// Signs an image with an MCUboot header and the signature TLVs.
        /// </summary>
        /// <param name="inputPath">The binary to sign.</param>
        /// <param name="outputPath">Where the signed image is written.</param>
        /// <param name="keyPath">The PEM private key.</param>
        /// <param name="version">The image version: major.minor.revision[+build].</param>
        /// <param name="headerSize">Size of the MCUboot header area of the device, in bytes.</param>
        /// <param name="slotSize">Usable size of the image slot of the device, in bytes.</param>
        /// <param name="writeAlignment">Flash write size of the device, in bytes.</param>
        /// <param name="output">Receives the lines that mcusign writes.</param>
        /// <param name="cancellationToken">Cancels the command, which kills the mcusign process.</param>
        /// <returns>The exit code, or <see langword="null"/> if mcusign isn't available.</returns>
        public static Task<int?> SignAsync(
            string inputPath,
            string outputPath,
            string keyPath,
            string version,
            uint headerSize,
            uint slotSize,
            int writeAlignment,
            Action<string> output,
            CancellationToken cancellationToken = default)
        {
            var arguments = new List<string>
            {
                "sign",
                inputPath,
                outputPath,
                "--key", keyPath,
                "--version", version,
                "--header-size", headerSize.ToString(CultureInfo.InvariantCulture),
                "--slot-size", slotSize.ToString(CultureInfo.InvariantCulture),
                "--align", writeAlignment.ToString(CultureInfo.InvariantCulture),
                "--pad-header",
            };

            return s_tool.RunAsync(arguments, output ?? MessageCentre.OutputMessage, cancellationToken);
        }
    }
}
