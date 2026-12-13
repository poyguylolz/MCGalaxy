/*
    Copyright 2012 MCForge
 
    Dual-licensed under the Educational Community License, Version 2.0 and
    the GNU General Public License, Version 3 (the "Licenses"); you may
    not use this file except in compliance with the Licenses. You may
    obtain a copy of the Licenses at
    
    https://opensource.org/license/ecl-2-0/
    https://www.gnu.org/licenses/gpl-3.0.html
    
    Unless required by applicable law or agreed to in writing,
    software distributed under the Licenses are distributed on an "AS IS"
    BASIS, WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express
    or implied. See the Licenses for the specific language governing
    permissions and limitations under the Licenses.
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using MCGalaxy.Config;
using MCGalaxy.Events.ServerEvents;

namespace MCGalaxy.Network
{
    /// <summary> Heartbeat to ClassiCube.net's web server. </summary>
    public sealed class ClassiCubeBeat : Heartbeat
    {
        string proxyUrl;
        public string LastResponse;
        bool checkedAddr;
        
        void CheckAddress() {
            string hostUrl = "";
            checkedAddr    = true;
            
            try {
                hostUrl = GetHost();
                proxyUrl = EnsureIPv4Url(hostUrl);
            } catch (Exception ex) {
                Logger.LogError("Error retrieving DNS information for " + hostUrl, ex);
            }
            
            // Replace www, as otherwise the 'Finding www.classicube.net url..'
            //  message appears as a clickable link in the Logs textbox in GUI
            hostUrl = hostUrl.Replace("www.", "");
            Logger.Log(LogType.SystemActivity, "Finding " + hostUrl + " url..");
        }

        // Optional OpenPort/public endpoint overrides. These files are read again for
        // each heartbeat, so their values can be changed without rebuilding MCGalaxy.
        const string PublicIPFile = "text/classicube-public-ip.txt";
        const string PublicPortFile = "text/classicube-public-port.txt";
        static bool warnedInvalidPublicIP, warnedInvalidPublicPort;
        // Log effective endpoints once when the first heartbeat is built after startup.
        static bool loggedStartupEndpointDebug;

        static string ReadOverrideFile(string path) {
            try {
                if (!File.Exists(path)) return null;
                string[] lines = File.ReadAllLines(path);
                foreach (string line in lines) {
                    string value = line.Trim();
                    if (value.Length == 0 || value.StartsWith("#")) continue;
                    return value;
                }
            } catch (Exception ex) {
                Logger.LogError("Error reading heartbeat override file " + path, ex);
            }
            return null;
        }

        static string GetPublicIPOverride() {
            string value = ReadOverrideFile(PublicIPFile);
            if (String.IsNullOrEmpty(value)) return null;

            IPAddress address;
            if (!IPAddress.TryParse(value, out address) ||
                address.AddressFamily != AddressFamily.InterNetwork) {
                if (!warnedInvalidPublicIP) {
                    Logger.Log(LogType.Warning, "Invalid IPv4 address in " + PublicIPFile + "; ignoring public IP override.");
                    warnedInvalidPublicIP = true;
                }
                return null;
            }
            return address.ToString();
        }

        static int GetPublicPortOverride() {
            string value = ReadOverrideFile(PublicPortFile);
            if (String.IsNullOrEmpty(value)) return 0;

            int port;
            if (!Int32.TryParse(value, out port) || port < 1 || port > 65535) {
                if (!warnedInvalidPublicPort) {
                    Logger.Log(LogType.Warning, "Invalid port in " + PublicPortFile + "; using the configured MCGalaxy port.");
                    warnedInvalidPublicPort = true;
                }
                return 0;
            }
            return port;
        }

        protected override string GetHeartbeatData()  {
            string name = Server.Config.Name;
            OnSendingHeartbeatEvent.Call(this, ref name);
            name = Colors.StripUsed(name);

            int publicPortOverride = GetPublicPortOverride();
            int publicPort = publicPortOverride == 0 ? Server.Config.Port : publicPortOverride;
            string publicIP = GetPublicIPOverride();

            if (!loggedStartupEndpointDebug) {
                string ipDescription = String.IsNullOrEmpty(publicIP)
                    ? "<not set; ClassiCube uses the heartbeat connection's source IP>"
                    : publicIP;
                string portSource = publicPortOverride == 0
                    ? " (from MCGalaxy's configured local port)"
                    : " (from " + PublicPortFile + ")";

                Logger.Log(LogType.SystemActivity,
                    "Heartbeat debug: local listener bind = " +
                    Server.Config.ListenIP + ":" + Server.Config.Port);
                Logger.Log(LogType.SystemActivity,
                    "Heartbeat debug: custom public IP loaded = " + ipDescription);
                Logger.Log(LogType.SystemActivity,
                    "Heartbeat debug: heartbeat port sent = " + publicPort + portSource);
                Logger.Log(LogType.SystemActivity,
                    "Heartbeat debug: IP file = " + PublicIPFile);
                loggedStartupEndpointDebug = true;
            }

            string data =
                "&port="     + publicPort +
                "&max="      + Server.Config.MaxPlayers +
                "&name="     + Uri.EscapeDataString(name) +
                "&public="   + Server.Config.Public +
                "&version=7" +
                "&salt="     + Auth.Salt +
                "&users="    + PlayerInfo.NonHiddenUniqueIPCount() +
                "&software=" + Uri.EscapeDataString(Server.SoftwareNameVersioned) +
                "&web="      + Server.Config.WebClient;

            // EXPERIMENTAL: ClassiCube's documented heartbeat API does not list an
            // "ip" parameter. The server may ignore this, but it is sent when configured.
            if (!String.IsNullOrEmpty(publicIP)) {
                data += "&ip=" + Uri.EscapeDataString(publicIP);
            }
            return data;
        }
        
        protected override void OnRequest(HttpWebRequest request) {
            if (!checkedAddr) CheckAddress();
            
            if (proxyUrl == null) return;
            request.Proxy = new WebProxy(proxyUrl);
        }
        
        protected override void OnResponse(WebResponse response) {
            string text = HttpUtil.GetResponseText(response);
            if (!NeedsProcessing(text)) return;
            
            if (!text.Contains("\"errors\":")) {
                OnSuccess(text);
            } else {
                string error = GetError(text);
                if (error == null) error = "Error while finding URL. Is the port open?";
                OnError(error);
            }
        }
        
        protected override void OnFailure(string response) {
            if (NeedsProcessing(response)) OnError(response);
        }
        
        
        bool NeedsProcessing(string text) {
            if (String.IsNullOrEmpty(text)) return false;
            if (text == LastResponse)       return false;
            
            // only need to process responses that have changed
            LastResponse = text;
            return true;
        }
        
        static void OnSuccess(string text) {
            text = Truncate(text);
            Server.UpdateUrl(text);
            File.WriteAllText("text/externalurl.txt", text);
            Logger.Log(LogType.SystemActivity, "Server URL found: " + text);
        }
        
        static void OnError(string error) {
            error = Truncate(error);
            Server.UpdateUrl(error);
            Logger.Log(LogType.Warning, error);
        }
        
        
        static string GetError(string json) {
            JsonReader reader = new JsonReader(json);
            // silly design, but form of json is:
            // {
            //   "errors": [ ["Error 1"], ["Error 2"] ],
            //   "response": "",
            //   "status": "fail"
            // }
            JsonObject obj = reader.Parse() as JsonObject;
            if (obj == null || !obj.ContainsKey("errors")) return null;
            
            JsonArray errors = obj["errors"] as JsonArray;
            if (errors == null) return null;

            foreach (object raw in errors) {
                JsonArray err = raw as JsonArray;
                if (err != null && err.Count > 0) return (string)err[0];
            }
            return null;
        }
        
        static string Truncate(string text) {
            if (text.Length < 256) return text;
            
            return text.Substring(0, 256) + "..";
        }
    }
}
