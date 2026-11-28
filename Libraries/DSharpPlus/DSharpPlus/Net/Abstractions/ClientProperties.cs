// This file is part of the DSharpPlus project.
//
// Copyright (c) 2015 Mike Santiago
// Copyright (c) 2016-2023 DSharpPlus Contributors
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Newtonsoft.Json;

namespace DSharpPlus.Net.Abstractions
{
    /// <summary>
    /// Represents data for identify payload's client properties.
    /// </summary>
    internal sealed class ClientProperties
    {
        private static readonly string s_launchId = Guid.NewGuid().ToString();
        private static readonly string s_heartbeatSessionId = Guid.NewGuid().ToString();

        [JsonProperty("os")]
        public string OperatingSystem
        {
            get
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    return "Windows";
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                    return "Linux";
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                    return "Mac OS X";

                var plat = RuntimeInformation.OSDescription.ToLowerInvariant();
                if (plat.Contains("freebsd"))
                    return "FreeBSD";
                else if (plat.Contains("openbsd"))
                    return "OpenBSD";
                else if (plat.Contains("netbsd"))
                    return "NetBSD";
                else if (plat.Contains("dragonfly"))
                    return "DragonFly";
                else if (plat.Contains("darwin"))
                    return "Mac OS X";
                else return plat.Contains("unix") ? "Unix" : "Windows";
            }
        }

        [JsonProperty("browser")]
        public string Browser
            => "Chrome";

        [JsonProperty("device")]
        public string Device
            => "";

        [JsonProperty("system_locale")]
        public string SystemLocale
            => Utilities.GetDiscordLocale();

        [JsonProperty("browser_user_agent")]
        public string BrowserUserAgent
            => Utilities.GetUserAgent();

        [JsonProperty("browser_version")]
        public string BrowserVersion
            => Utilities.BrowserVersion;

        [JsonProperty("os_version")]
        public string OSVersion
            => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "10" : Environment.OSVersion.Version.Major.ToString();

        [JsonProperty("referrer")]
        public string Referrer
            => "";

        [JsonProperty("referring_domain")]
        public string ReferringDomain
            => "";

        [JsonProperty("referrer_current")]
        public string ReferrerCurrent
            => "";

        [JsonProperty("referring_domain_current")]
        public string ReferringDomainCurrent
            => "";

        [JsonProperty("release_channel")]
        public string ReleaseChannel
            => "stable";

        [JsonProperty("client_build_number")]
        public int ClientBuildNumber
            => DiscordClient.ClientBuildNumber;

        [JsonProperty("client_event_source")]
        public object ClientEventSource
            => null;

        [JsonProperty("has_client_mods")]
        public bool HasClientMods
            => false;

        [JsonProperty("client_launch_id")]
        public string ClientLaunchId
            => s_launchId;

        [JsonProperty("client_heartbeat_session_id")]
        public string ClientHeartbeatSessionId
            => s_heartbeatSessionId;
    }
}
