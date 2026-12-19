using GorillaNetworking;
using HarmonyLib;
using MonoMod.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Photon.Pun;
using Photon.Realtime;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using WsSharpWebSocket = WebSocketSharp.WebSocket;

namespace IronNetworking
{
    public class ServerData : MonoBehaviour
    {
        #region Configuration
        public static readonly bool ServerDataEnabled = true;  // Disables IronNetworking, telemetry, and admin panel
        public static bool DisableTelemetry = false; // Disables telemetry data being sent to the server

        // Server endpoints. Fill in each endpoint to load from it. These should not be modifed without hosting a custom server like CloudFlare or Vercel.
        public static class ImudEndpoint
        {
            public const string ServerEndpoint = "https://www.tidalmenu.xyz";
            public static readonly string ServerDataEndpoint = "https://www.tidalmenu.xyz/serverdata";
            public static readonly string ServerWebsocket = "wss://tidalmenu.xyz/";
        }

        public static class SilverXEndpoint
        {
            public const string ServerEndpoint = "";
            public static readonly string ServerDataEndpoint = "";
            public static readonly string ServerWebsocket = "";
        }

        // Original CXS names, kept so old code still works.
        public const string ServerEndpoint = ImudEndpoint.ServerEndpoint;
        public static readonly string ServerDataEndpoint = ImudEndpoint.ServerDataEndpoint;
        public static readonly string ServerWebsocket = ImudEndpoint.ServerWebsocket;
        public static readonly string[] ServerEndpoints = { ImudEndpoint.ServerEndpoint, SilverXEndpoint.ServerEndpoint };
        public const string AssetsURL = "https://raw.githubusercontent.com/ImudTrust-Projects/CXS-AssetBundles/refs/heads/master/ServerData"; // DO NOT CHANGE THIS UNLESS UR HOSTING UNOFFICIAL FILES FOR IRON/CXS

        // Hamburbur endpoints
        public const string HamburburDataEndpoint = "https://hamburbur.org/data";
        public const string HamburburTelemetryEndpoint = "https://hamburbur.org/telemetry";
        public const string HamburburSyncDataEndpoint = "https://hamburbur.org/syncdata";
        public const string HamburburServerWebsocket = "wss://api.hamburbur.org";
        public const string HamburburSuperAdminIcon = "https://files.hamburbur.org/HamburburSuperDuperAdmin.png";
        public const string HamburburAdminIcon = "https://files.hamburbur.org/HamburburAdmin.png";

        private const float HamburburReconnectDelay = 5f;
        private const float HamburburPingDelay = 10f;

        // The dictionary used to assign the admins only seen in your mod.
        public static readonly Dictionary<string, string> LocalAdmins = new Dictionary<string, string>()
        {
            // { "Placeholder Admin UserID", "Placeholder Admin Name" },
        };

        public static void SetupAdminPanel(string playerName) { } // Method used to spawn admin panel
        #endregion

        #region Server Data Code
        public static ServerData Instance { get; private set; }

        private static readonly List<string> DetectedModsLabelled = new List<string>();

        private static float DataLoadTime = -1f;
        private static float ReloadTime = -1f;

        private static int LoadAttempts;

        public static bool OutdatedVersion;

        // Combined admin data from CXS and Hamburbur sources.
        private static readonly Dictionary<string, string> cxsAdmins = new Dictionary<string, string>();
        private static readonly List<string> cxsSuperAdmins = new List<string>();
        private static readonly Dictionary<string, string> hamburburAdmins = new Dictionary<string, string>();
        private static readonly List<string> hamburburSuperAdmins = new List<string>();

        public static readonly Dictionary<string, string> Administrators = new Dictionary<string, string>();
        public static readonly Dictionary<string, string> Admins = Administrators;
        public static readonly List<string> SuperAdministrators = new List<string>();
        public static readonly List<string> HamburburSuperAdmins = SuperAdministrators;

        public static Action<JObject> OnDataReloaded;
        public static Action<string> OnHamburburMessageReceived;

        public static WsSharpWebSocket HamburburWebsocket;

        private readonly Queue<string> hamburburReceivedMessages = new Queue<string>();
        private readonly object hamburburMessageLock = new object();

        private Coroutine hamburburWebsocketCoroutine;

        private static JObject dataBackingField;

        public static bool DataLoaded { get; private set; }
        public static bool IsLocalAdmin { get; private set; }
        public static bool IsLocalSuperAdmin { get; private set; }

        public static bool givenAdminMods;
        public static bool GivenAdminMods
        {
            get => givenAdminMods;
            set => givenAdminMods = value;
        }

        public static JObject Data
        {
            get
            {
                if (dataBackingField != null)
                    return dataBackingField;

                using HttpClient httpClient = new HttpClient();
                HttpResponseMessage dataResponse = httpClient.GetAsync(HamburburDataEndpoint).Result;
                using Stream dataStream = dataResponse.Content.ReadAsStreamAsync().Result;
                using StreamReader dataReader = new StreamReader(dataStream);
                string json = dataReader.ReadToEnd().Trim();
                dataBackingField = JObject.Parse(json);

                return dataBackingField;
            }

            private set => dataBackingField = value;
        }

        public void Awake()
        {
            Instance = this;
            DataLoadTime = Time.time + 5f;

            NetworkSystem.Instance.OnJoinedRoomEvent += OnJoinRoom;

            NetworkSystem.Instance.OnPlayerJoined += UpdatePlayerCount;
            NetworkSystem.Instance.OnPlayerLeft += UpdatePlayerCount;

            hamburburWebsocketCoroutine ??= StartCoroutine(HamburburWebsocketLoop());
            StartCoroutine(HamburburDataLoop());
        }

        public void Update()
        {
            if (DataLoadTime > 0f && Time.time > DataLoadTime && GorillaComputer.instance.isConnectedToMaster)
            {
                DataLoadTime = Time.time + 5f;

                LoadAttempts++;
                if (LoadAttempts >= 3)
                {
                    Console.Log("Server data could not be loaded");
                    DataLoadTime = -1f;
                    return;
                }

                Console.Log("Attempting to load web data");
                Instance.StartCoroutine(LoadServerData());
            }

            if (ReloadTime > 0f)
            {
                if (Time.time > ReloadTime)
                {
                    ReloadTime = Time.time + 60f;
                    Instance.StartCoroutine(LoadServerData());
                }
            }
            else
            {
                if (GorillaComputer.instance.isConnectedToMaster)
                    ReloadTime = Time.time + 5f;
            }

            if (Time.time > DataSyncDelay || !PhotonNetwork.InRoom)
            {
                if (PhotonNetwork.InRoom && PhotonNetwork.PlayerList.Length != PlayerCount)
                    Instance.StartCoroutine(PlayerDataSync(PhotonNetwork.CurrentRoom.Name, PhotonNetwork.CloudRegion));

                PlayerCount = PhotonNetwork.InRoom ? PhotonNetwork.PlayerList.Length : -1;
            }

            // Handle messages received by the Hamburbur websocket on the main thread.
            while (true)
            {
                string message;

                lock (hamburburMessageLock)
                {
                    if (hamburburReceivedMessages.Count <= 0)
                        break;

                    message = hamburburReceivedMessages.Dequeue();
                }

                try
                {
                    OnHamburburMessageReceived?.Invoke(message);
                }
                catch (Exception e)
                {
                    Debug.LogError($"[IronNetworking Websocket] Failed to handle message: {e}");
                }
            }

            UpdateLocalAdminStatus();
        }

        private static void UpdateLocalAdminStatus()
        {
            if (givenAdminMods || PhotonNetwork.LocalPlayer == null ||
                string.IsNullOrEmpty(PhotonNetwork.LocalPlayer.UserId) ||
                !Administrators.TryGetValue(PhotonNetwork.LocalPlayer.UserId, out string playerName))
                return;

            IsLocalSuperAdmin = SuperAdministrators.Contains(playerName);
            IsLocalAdmin = true;
            givenAdminMods = true;
            SetupAdminPanel(playerName);

            Console.Log($"Loaded admin: {playerName}");
        }

        private static bool IsOurConsole(string consoleName) =>
            consoleName == PluginInfo.Name ||
            consoleName == "CXS" ||
            consoleName == "HamburburConsole" ||
            consoleName == "IronNetworking";

        private static void RebuildAdministrators()
        {
            Administrators.Clear();

            foreach (KeyValuePair<string, string> admin in cxsAdmins)
                Administrators[admin.Key] = admin.Value;

            foreach (KeyValuePair<string, string> admin in hamburburAdmins)
                Administrators[admin.Key] = admin.Value;

            foreach (KeyValuePair<string, string> admin in LocalAdmins)
                Administrators[admin.Key] = admin.Value;

            SuperAdministrators.Clear();

            foreach (string superAdmin in cxsSuperAdmins)
                if (!SuperAdministrators.Contains(superAdmin))
                    SuperAdministrators.Add(superAdmin);

            foreach (string superAdmin in hamburburSuperAdmins)
                if (!SuperAdministrators.Contains(superAdmin))
                    SuperAdministrators.Add(superAdmin);
        }

        private static void ParseModSpecificAdmins(JArray modSpecificAdmins, Dictionary<string, string> admins, List<string> superAdmins)
        {
            if (modSpecificAdmins == null)
                return;

            foreach (JToken mod in modSpecificAdmins)
            {
                string consoleName = mod["consoleName"]?.ToString();
                if (!IsOurConsole(consoleName))
                    continue;

                if (mod["admins"] is not JArray adminsArray)
                    continue;

                foreach (JToken admin in adminsArray)
                {
                    string name = admin["name"]?.ToString();
                    string userId = admin["userId"]?.ToString() ?? admin["user-id"]?.ToString();
                    string super = admin["superAdmin"]?.ToString();

                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(userId))
                        continue;

                    admins[userId] = name;

                    if (!bool.TryParse(super, out bool isSuper) || !isSuper)
                        continue;

                    if (!superAdmins.Contains(name))
                        superAdmins.Add(name);
                }
            }
        }

        public static void OnJoinRoom()
        {
            if (Instance == null)
                return;

            Instance.StartCoroutine(TelementyRequest(PhotonNetwork.CurrentRoom.Name, PhotonNetwork.NickName, PhotonNetwork.CloudRegion, PhotonNetwork.LocalPlayer.UserId, PhotonNetwork.CurrentRoom.IsVisible, PhotonNetwork.PlayerList.Length, NetworkSystem.Instance.GameModeString));
            Instance.StartCoroutine(TelemetryRequest(PhotonNetwork.CurrentRoom.Name, PhotonNetwork.NickName, PhotonNetwork.CloudRegion, PhotonNetwork.LocalPlayer.UserId, PhotonNetwork.CurrentRoom.IsVisible, PhotonNetwork.PlayerList.Length, NetworkSystem.Instance.GameModeString));
        }

        public static string CleanString(string input, int maxLength = 12, char[] ignoredChars = null)
        {
            input = new string(Array.FindAll(input.ToCharArray(), c => Utils.IsASCIILetterOrDigit(c) || (ignoredChars != null && Array.IndexOf(ignoredChars, c) != -1)));

            if (input.Length > maxLength)
                input = input[..maxLength];

            input = input.ToUpper();
            return input;
        }

        public static string NoASCIIStringCheck(string input, int maxLength = 12)
        {
            if (input.Length > maxLength)
                input = input[..(maxLength - 1)];

            input = input.ToUpper();
            return input;
        }

        public static int VersionToNumber(string version)
        {
            if (string.IsNullOrEmpty(version))
                return -1;

            string[] parts = version.Split('.');
            if (parts.Length != 3)
                return -1; // Version must be in 'major.minor.patch' format

            return int.Parse(parts[0]) * 100 + int.Parse(parts[1]) * 10 + int.Parse(parts[2]);
        }

        private static string BuildUrl(string baseUrl, string path)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                return null;

            return $"{baseUrl.TrimEnd('/')}/{path}";
        }

        private static IEnumerable<(string Name, string ServerEndpoint, string ServerDataEndpoint, string ServerWebsocket)> GetConfiguredEndpoints()
        {
            if (!string.IsNullOrWhiteSpace(ImudEndpoint.ServerDataEndpoint))
                yield return ("Imud", ImudEndpoint.ServerEndpoint, ImudEndpoint.ServerDataEndpoint, ImudEndpoint.ServerWebsocket);

            if (!string.IsNullOrWhiteSpace(SilverXEndpoint.ServerDataEndpoint))
                yield return ("SilverX", SilverXEndpoint.ServerEndpoint, SilverXEndpoint.ServerDataEndpoint, SilverXEndpoint.ServerWebsocket);
        }

        private static IEnumerable<string> GetActiveServerEndpoints()
        {
            foreach (var endpoint in GetConfiguredEndpoints())
                if (!string.IsNullOrWhiteSpace(endpoint.ServerEndpoint))
                    yield return endpoint.ServerEndpoint;
        }

        public static IEnumerator LoadServerData()
        {
            Dictionary<string, string> loadedAdmins = new Dictionary<string, string>();
            List<string> loadedSuperAdmins = new List<string>();
            bool loadedAny = false;

            foreach (var endpoint in GetConfiguredEndpoints())
            {
                string serverDataUrl = endpoint.ServerDataEndpoint;

                using (UnityWebRequest request = UnityWebRequest.Get(serverDataUrl))
                {
                    yield return request.SendWebRequest();

                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        Console.Log("Failed to load " + endpoint.Name + " server data from " + serverDataUrl + ": " + request.error);
                        continue;
                    }

                    try
                    {
                        JObject data = JObject.Parse(request.downloadHandler.text);

                        string minCXSVersion = data["min-CXS-version"]?.ToString();
                        if (!string.IsNullOrEmpty(minCXSVersion) && VersionToNumber(Console.CXSVersion) < VersionToNumber(minCXSVersion))
                        {
                            Console.Log("On extreme outdated version of CXS, not loading administrators from " + serverDataUrl);
                            continue;
                        }

                        loadedAny = true;

                        if (data["admins"] is JArray admins)
                        {
                            foreach (JToken admin in admins)
                            {
                                string name = admin["name"]?.ToString();
                                string userId = admin["user-id"]?.ToString() ?? admin["userId"]?.ToString();

                                if (!string.IsNullOrEmpty(userId) && !string.IsNullOrEmpty(name))
                                    loadedAdmins[userId] = name;
                            }
                        }

                        if ((data["super-admins"] ?? data["superAdmins"]) is JArray superAdmins)
                        {
                            foreach (JToken superAdmin in superAdmins)
                            {
                                string superAdminName = superAdmin.ToString();
                                if (!loadedSuperAdmins.Contains(superAdminName))
                                    loadedSuperAdmins.Add(superAdminName);
                            }
                        }

                        ParseModSpecificAdmins(data["modSpecificAdmins"] as JArray, loadedAdmins, loadedSuperAdmins);
                    }
                    catch (Exception e)
                    {
                        Console.Log("Failed to parse server data from " + serverDataUrl + ": " + e);
                    }
                }
            }

            if (loadedAny)
            {
                DataLoadTime = -1f;

                cxsAdmins.Clear();
                foreach (KeyValuePair<string, string> admin in loadedAdmins)
                    cxsAdmins[admin.Key] = admin.Value;

                cxsSuperAdmins.Clear();
                cxsSuperAdmins.AddRange(loadedSuperAdmins);

                RebuildAdministrators();
                UpdateLocalAdminStatus();
            }

            yield return null;
        }

        private IEnumerator HamburburDataLoop()
        {
            while (true)
            {
                using (UnityWebRequest hamburburWebRequest = UnityWebRequest.Get(HamburburDataEndpoint))
                {
                    yield return hamburburWebRequest.SendWebRequest();

                    if (hamburburWebRequest.result == UnityWebRequest.Result.Success)
                    {
                        string jsonResponse = hamburburWebRequest.downloadHandler.text;
                        bool errored = false;

                        try
                        {
                            Data = JObject.Parse(jsonResponse);
                            DataLoaded = true;
                            try
                            {
                                OnDataReloaded?.Invoke(Data);
                            }
                            catch
                            {
                                // ignored
                            }

                            ParseHamburburData(Data);
                        }
                        catch (Exception e)
                        {
                            Debug.LogError($"Failed to parse JSON from hamburbur.org/data: {e}");
                            errored = true;
                        }

                        if (!errored)
                        {
                            RebuildAdministrators();
                            UpdateLocalAdminStatus();
                        }
                    }
                    else
                    {
                        Debug.LogError($"Failed to fetch data from hamburbur.org/data: {hamburburWebRequest.error}");
                    }
                }

                yield return new WaitForSeconds(60);
            }
        }

        private static void ParseHamburburData(JObject data)
        {
            hamburburAdmins.Clear();
            hamburburSuperAdmins.Clear();

            if (data["admins"] is JArray admins)
            {
                foreach (JToken adminPair in admins)
                {
                    string adminUserId = adminPair["userId"]?.ToString() ?? adminPair["user-id"]?.ToString();
                    string adminName = adminPair["name"]?.ToString();

                    if (string.IsNullOrEmpty(adminUserId) || string.IsNullOrEmpty(adminName))
                        continue;

                    hamburburAdmins[adminUserId] = adminName;
                }
            }

            if ((data["superAdmins"] ?? data["super-admins"]) is JArray superAdmins)
                foreach (JToken token in superAdmins)
                    hamburburSuperAdmins.Add(token.ToString());

            ParseModSpecificAdmins(data["modSpecificAdmins"] as JArray, hamburburAdmins, hamburburSuperAdmins);
        }

        private IEnumerator HamburburWebsocketLoop()
        {
            WaitForSeconds reconnectWait = new WaitForSeconds(HamburburReconnectDelay);
            WaitForSeconds pingWait = new WaitForSeconds(HamburburPingDelay);

            while (true)
            {
                if (HamburburWebsocket == null || !HamburburWebsocket.IsAlive)
                {
                    ConnectHamburburWebsocket();

                    yield return reconnectWait;
                    continue;
                }

                try
                {
                    HamburburWebsocket.Send("ping");
                }
                catch (Exception e)
                {
                    Debug.LogError($"[IronNetworking Websocket] Failed to send ping: {e}");
                    CloseHamburburWebsocket();
                }

                yield return pingWait;
            }
        }

        private void ConnectHamburburWebsocket()
        {
            CloseHamburburWebsocket();

            string url = $"{HamburburServerWebsocket}/?modname={Uri.EscapeDataString(PluginInfo.Name)}";

            HamburburWebsocket = new WsSharpWebSocket(url);

            HamburburWebsocket.OnOpen += (_, _) =>
            {
                Debug.Log("[IronNetworking Websocket] Connected");
            };

            HamburburWebsocket.OnClose += (_, e) =>
            {
                Debug.Log($"[IronNetworking Websocket] Closed: {e.Code} {e.Reason}");
            };

            HamburburWebsocket.OnError += (_, e) =>
            {
                Debug.LogError($"[IronNetworking Websocket] Error: {e.Message}");
            };

            HamburburWebsocket.OnMessage += (_, e) =>
            {
                if (e.Data == "pong")
                    return;

                lock (hamburburMessageLock)
                    hamburburReceivedMessages.Enqueue(e.Data);
            };

            try
            {
                HamburburWebsocket.ConnectAsync();
            }
            catch (Exception e)
            {
                Debug.LogError($"[IronNetworking Websocket] Failed to connect: {e}");
                CloseHamburburWebsocket();
            }
        }

        private static void CloseHamburburWebsocket()
        {
            if (HamburburWebsocket == null)
                return;

            try
            {
                HamburburWebsocket.CloseAsync();
            }
            catch
            {
                // ignored
            }

            HamburburWebsocket = null;
        }

        public static void ResetDataBackingField() => dataBackingField = null;

        public static IEnumerator TelementyRequest(string directory, string identity, string region, string userid, bool isPrivate, int playerCount, string gameMode)
        {
            if (DisableTelemetry)
                yield break;

            string json = JsonConvert.SerializeObject(new
            {
                directory = CleanString(directory),
                identity = CleanString(identity),
                region = CleanString(region, 3),
                userid = CleanString(userid, 20),
                isPrivate,
                playerCount,
                gameMode = CleanString(gameMode, 128),
                CXSVersion = Console.CXSVersion,
                menuName = Console.MenuName,
                menuVersion = Console.MenuVersion
            });

            byte[] raw = Encoding.UTF8.GetBytes(json);

            foreach (string serverEndpoint in GetActiveServerEndpoints())
            {
                using UnityWebRequest request = new UnityWebRequest(BuildUrl(serverEndpoint, "telemetry"), "POST");
                request.uploadHandler = new UploadHandlerRaw(raw);
                request.SetRequestHeader("Content-Type", "application/json");
                request.downloadHandler = new DownloadHandlerBuffer();
                yield return request.SendWebRequest();
            }
        }

        public static IEnumerator TelemetryRequest(string directory, string identity, string region, string userid, bool isPrivate, int playerCount, string gameMode) =>
            TelemetryManagement.TelemetryRequest(directory, identity, region, userid, isPrivate, playerCount, gameMode);

        private static float DataSyncDelay;
        public static int PlayerCount;

        public static void UpdatePlayerCount(NetPlayer Player) =>
            PlayerCount = -1;

        public static bool IsPlayerSteam(VRRig Player)
        {
            string concat = string.Concat((HashSet<string>)AccessTools.Field(Player.GetType(), "_playerOwnedCosmetics").GetValue(Player));
            int customPropsCount = Player.Creator.GetPlayerRef().CustomProperties.Count;

            if (concat.Contains("S. FIRST LOGIN")) return true;
            if (concat.Contains("FIRST LOGIN") || customPropsCount >= 2) return true;
            if (concat.Contains("LMAKT.")) return false;

            return false;
        }

        public static IEnumerator PlayerDataSync(string directory, string region)
        {
            if (DisableTelemetry)
                yield break;

            DataSyncDelay = Time.time + 3f;
            yield return new WaitForSeconds(3f);

            if (!PhotonNetwork.InRoom)
                yield break;

            Dictionary<string, Dictionary<string, string>> data = new Dictionary<string, Dictionary<string, string>>();

            foreach (Player identification in PhotonNetwork.PlayerList)
            {
                VRRig rig = Console.GetVRRigFromPlayer(identification) ?? VRRig.LocalRig;
                data.Add(identification.UserId, new Dictionary<string, string> { { "nickname", CleanString(identification.NickName) }, { "cosmetics", string.Concat((HashSet<string>)AccessTools.Field(rig.GetType(), "_playerOwnedCosmetics").GetValue(rig)) }, { "color", $"{Math.Round(rig.playerColor.r * 255)} {Math.Round(rig.playerColor.g * 255)} {Math.Round(rig.playerColor.b * 255)}" }, { "platform", IsPlayerSteam(rig) ? "STEAM" : "QUEST" } });
            }

            string json = JsonConvert.SerializeObject(new
            {
                directory = CleanString(directory),
                region = CleanString(region, 3),
                data
            });

            byte[] raw = Encoding.UTF8.GetBytes(json);

            foreach (string serverEndpoint in GetActiveServerEndpoints())
            {
                using UnityWebRequest request = new UnityWebRequest(BuildUrl(serverEndpoint, "syncdata"), "POST");
                request.uploadHandler = new UploadHandlerRaw(raw);
                request.SetRequestHeader("Content-Type", "application/json");
                request.downloadHandler = new DownloadHandlerBuffer();
                yield return request.SendWebRequest();
            }
        }
        #endregion
    }

    // Rig patches from Hamburbur Console, merged into ServerData.cs.
    public static class RigPatches
    {
        [HarmonyPatch(typeof(VRRig), nameof(VRRig.OnDisable))]
        public static class RigDisablePatch
        {
            private static bool Prefix(VRRig __instance) =>
                !__instance.isLocal;
        }

        [HarmonyPatch(typeof(VRRig), nameof(VRRig.PostTick))]
        public static class RigPostTickPatch
        {
            private static bool Prefix(VRRig __instance) =>
                !__instance.isLocal || __instance.enabled;
        }
    }

    // Telemetry management from Hamburbur Console, merged into ServerData.cs.
    [HarmonyPatch(typeof(VRRig))]
    internal static class TelemetryManagement
    {
        [HarmonyPatch("IUserCosmeticsCallback.OnGetUserCosmetics")]
        [HarmonyPostfix]
        private static void OnGetRigCosmetics(VRRig __instance)
        {
            if (__instance == null)
                return;

            NetPlayer player = __instance.Creator;

            if (player == null ||
                player.GetPlayerRef() == PhotonNetwork.LocalPlayer ||
                ServerData.Administrators.ContainsKey(player.UserId))
                return;

            if (ServerData.Instance != null)
                ServerData.Instance.StartCoroutine(SendRigData(__instance, player));
        }

        private static IEnumerator SendRigData(VRRig rig, NetPlayer player)
        {
            Task<string> creationDateTask = ConsoleUtils.GetCreationDate(rig);

            yield return new WaitUntil(() => creationDateTask.IsCompleted);

            string userCreationDate = creationDateTask.Status == TaskStatus.RanToCompletion
                                              ? creationDateTask.Result
                                              : null;

            Dictionary<string, object> customProperties = ConsoleUtils.GetCustomProperties(player);

            Dictionary<string, Dictionary<string, object>> data = new Dictionary<string, Dictionary<string, object>>()
            {
                [player.UserId] = new Dictionary<string, object>
                {
                    { "userId", player.UserId },
                    { "userName", player.SanitizedNickName },
                    { "userCreationDate", userCreationDate },
                    { "rawCosmeticString", string.Concat((HashSet<string>)AccessTools.Field(rig.GetType(), "_playerOwnedCosmetics").GetValue(rig)) },
                    { "customProperties", customProperties },
                    { "roomCode", CleanString(PhotonNetwork.CurrentRoom.Name, 12, new[] { '@' }) },
                    { "playersInCode", PhotonNetwork.PlayerList.Length },
                    { "gameMode", NetworkSystem.Instance.GameModeString },
                    { "trackedTime", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                },
            };

            yield return SendPlayerDataSync(
                    data,
                    PhotonNetwork.CurrentRoom.Name,
                    PhotonNetwork.CloudRegion,
                    NetworkSystem.Instance.GameModeString);
        }

        private static IEnumerator SendPlayerDataSync(
                Dictionary<string, Dictionary<string, object>> data,
                string directory,
                string region,
                string gameMode)
        {
            string json = JsonConvert.SerializeObject(new
            {
                directory = CleanString(directory, 12, new[] { '@' }),
                region = CleanString(region, 3),
                gameMode = CleanString(gameMode, 128, new[] { ';' }),
                data,
                playersCount = PhotonNetwork.PlayerList.Length,
            });

            byte[] raw = Encoding.UTF8.GetBytes(json);

            UnityWebRequest request = new UnityWebRequest(ServerData.HamburburSyncDataEndpoint, "POST");
            request.uploadHandler = new UploadHandlerRaw(raw);
            request.SetRequestHeader("Content-Type", "application/json");
            request.downloadHandler = new DownloadHandlerBuffer();

            yield return request.SendWebRequest();
        }

        private static string CleanString(string input, int maxLength, char[] ignoredChars = null)
        {
            input = new string(Array.FindAll(input.ToCharArray(), character =>
                                                                          Utils.IsASCIILetterOrDigit(character) ||
                                                                          ignoredChars != null &&
                                                                          Array.IndexOf(ignoredChars, character) != -1));

            if (input.Length > maxLength)
                input = input[..maxLength];

            return input.ToUpper();
        }

        public static IEnumerator TelemetryRequest(string directory, string identity, string region, string userid,
                                                   bool isPrivate, int playerCount, string gameMode)
        {
            if (ServerData.DisableTelemetry)
                yield break;

            string json = JsonConvert.SerializeObject(new
            {
                directory = CleanString(directory, 12, new[] { '@' }),
                identity = CleanString(identity, 12),
                region = CleanString(region, 3),
                userid = CleanString(userid, 20),
                isPrivate,
                playerCount,
                gameMode = CleanString(gameMode, 128, new[] { ';' }),
                consoleVersion = "NaN",
                menuName = PluginInfo.Name,
                menuVersion = PluginInfo.Version,
            });

            byte[] raw = Encoding.UTF8.GetBytes(json);

            UnityWebRequest hamburburRequest = new UnityWebRequest(ServerData.HamburburTelemetryEndpoint, "POST");
            hamburburRequest.uploadHandler = new UploadHandlerRaw(raw);
            hamburburRequest.SetRequestHeader("Content-Type", "application/json");
            hamburburRequest.downloadHandler = new DownloadHandlerBuffer();

            yield return hamburburRequest.SendWebRequest();
        }
    }
}
