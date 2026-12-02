// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using nanoFramework.Tools.Debugger;
using nanoFramework.Tools.Debugger.PortSerial;
using nanoFramework.Tools.Debugger.PortTcpIp;
using nanoFramework.Tools.Debugger.WireProtocol;

namespace nanoFramework.Tools.VisualStudio.Extension
{
    public interface INanoDeviceCommService
    {
        PortBase DebugClient { get; }

        /// <summary>
        /// The manager of the network devices, which are the ones found by discovery.
        /// </summary>
        PortTcpIpManager NetworkManager { get; }

        /// <summary>
        /// The manager of the serial devices.
        /// </summary>
        PortSerialManager SerialManager { get; }

        NanoDeviceBase Device { get; }

        bool SelectDevice(string description);

        TaskAwaiter GetAwaiter();
    }
}
