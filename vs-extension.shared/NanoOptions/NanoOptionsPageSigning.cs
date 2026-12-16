//
// Copyright (c) .NET Foundation and Contributors
// See LICENSE file in the project root for full license information.
//

using System.ComponentModel;
using System.Drawing.Design;
using System.Windows.Forms;
using System.Windows.Forms.Design;

namespace nanoFramework.Tools.VisualStudio.Extension
{
    /// <summary>
    /// Tools › Options › .NET nanoFramework › Signing: signing of the deployment image of devices that use MCUboot.
    /// </summary>
    public class NanoOptionsPageSigning : NanoOptionsPage
    {
        private const string SigningCategory = "Signing";

        [Category(SigningCategory)]
        [DisplayName("Signing key")]
        [Description("PEM private key used to sign the deployment image. When empty nothing is signed and the application is deployed as usual.")]
        [DefaultValue("")]
        [Editor(typeof(SigningKeyFileNameEditor), typeof(UITypeEditor))]
        public string SigningKeyPath { get; set; } = string.Empty;

        [Category(SigningCategory)]
        [DisplayName("Deploy signed binary")]
        [Description("Signs the binary with all the assemblies of the application, using the signing key, and deploys that image instead of the individual assemblies. It needs a signing key and a device with MCUboot, otherwise the application is deployed as usual.")]
        [DefaultValue(false)]
        public bool DeploySignedBinary { get; set; }

        protected override void LoadSettings()
        {
            SigningKeyPath = NanoSettings.SigningKeyPath;
            DeploySignedBinary = NanoSettings.DeploySignedBinary;
        }

        protected override void SaveSettings()
        {
            NanoSettings.SigningKeyPath = SigningKeyPath?.Trim().Trim('"');
            NanoSettings.DeploySignedBinary = DeploySignedBinary;
        }

        /// <summary>
        /// File picker for the signing key, a PEM file.
        /// </summary>
        private sealed class SigningKeyFileNameEditor : FileNameEditor
        {
            protected override void InitializeDialog(OpenFileDialog openFileDialog)
            {
                base.InitializeDialog(openFileDialog);

                openFileDialog.Title = "Select signing key";
                openFileDialog.Filter = "PEM key (*.pem)|*.pem|All files (*.*)|*.*";
            }
        }
    }
}
