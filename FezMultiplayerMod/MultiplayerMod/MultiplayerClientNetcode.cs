using FezGame.Services;
using FezSharedTools;
using MonoMod.RuntimeDetour;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace FezGame.MultiplayerMod
{
    public enum ConnectionState
    {
        Disconnected,
        Connecting,
        Connected
    }
    public abstract class MultiplayerClientNetcode : SharedNetcode<PlayerMetadata>, IDisposable
    {
        internal volatile Stopwatch LastExtraMessageUpdate = Stopwatch.StartNew();
        internal volatile Stopwatch LastMainMessageUpdate = Stopwatch.StartNew();
        internal volatile string ExtraMessage;
        protected static void LogStatus(LogSeverity severity, string message, bool extra = false)
        {
            FezSharedTools.SharedTools.LogWarning(typeof(MultiplayerClientNetcode).Name, message, severity);
            if (Instance != null)
            {
                if (extra)
                {
                    Instance.ExtraMessage = message;
                    Instance.LastExtraMessageUpdate.Restart();
                }
                else
                {
                    Instance.ErrorMessage = message;
                    Instance.LastMainMessageUpdate.Restart();
                }
            }
        }

        private Thread listenerThread;

        public ConnectionState ActiveConnectionState
        {
            get
            {
                //I think this looks nicer than a long sequence of ternary operators 
                if (listening)
                {
                    return ConnectionState.Connected;
                }
                else if (listenerThread != null && listenerThread.IsAlive)
                {
                    return ConnectionState.Connecting;
                }
                else
                {
                    return ConnectionState.Disconnected;
                }
            }
        }

        public IPEndPoint RemoteEndpoint = null;

        public Guid MyUuid { get; private set; }
        public volatile PlayerMetadata MyPlayerMetadata = null;

        public override ConcurrentDictionary<Guid, PlayerMetadata> Players { get; } = new ConcurrentDictionary<Guid, PlayerMetadata>();

        private volatile bool listening;

        public PlayerAppearance MyAppearance;
        private volatile bool MyAppearanceChanged = false;
        private volatile bool RefetchSaveData = false;

        public volatile uint ConnectionLatencyUpDown = 0;

        public string MyPlayerName
        {
            get => MyAppearance.PlayerName;
            set
            {
                MyAppearance.PlayerName = value;
                MyAppearanceChanged = true;
            }
        }

        public volatile bool SyncTimeOfDay;
        /// <summary>
        /// The amount of time, in ticks, to retry reconnecting to the server if the connection is somehow lost
        /// </summary>
        private static readonly long reconnectTimeout = TimeSpan.FromSeconds(10).Ticks;

        public event Action OnUpdate = () => { };
        public event Action OnBeforeSendData = () => { };
        public event Action OnDispose = () => { };
        public event Action OnConnect = () => { };
        public event Action OnDisconnect = () => { };

        internal static MultiplayerClientNetcode Instance;
        public readonly MultiplayerClientSettings Settings;

        /// <summary>
        /// Creates a new instance of this class with the provided parameters.
        /// For any errors that get encountered see <see cref="ErrorMessage"/> an <see cref="FatalException"/>
        /// </summary>
        /// <param name="settings">The <see cref="MultiplayerClientSettings"/> to use to create this instance.</param>
        internal MultiplayerClientNetcode(MultiplayerClientSettings settings)
        {
            Instance = this;
            Settings = settings;
            listening = false;
            SyncWorldState = settings.SyncWorldState;
            SyncTimeOfDay = settings.SyncTimeOfDay;
            MyAppearance = new PlayerAppearance(settings.MyPlayerName, settings.Appearance);

            SaveDataObserver.OnSaveSlotChanged += () =>
            {
                RefetchSaveData = true;
            };
            Action<Action<GameStateManager>, GameStateManager> OnClearSaveFile = (original, self) =>
            {
                original(self);
                RefetchSaveData = true;
            };
            var h = new Hook(
                typeof(GameStateManager).GetMethod("ClearSaveFile"),
                OnClearSaveFile
            );

        }

        private const long MIN_MESSAGE_INTERVAL_MILLISECONDS = 16;
        private const int ReadWriteTimeout_Millis = 5000;
        public void ConnectToServerAsync(IPEndPoint endpoint, bool? syncTime = null, bool? syncWorld = null)
        {
            if (disposed)
            {
                throw new ObjectDisposedException(this.GetType().Name);
            }
            if ((listenerThread != null && listenerThread.IsAlive) || (RemoteEndpoint != null))
            {
                //TODO already connected to somewhere
                LogStatus(LogSeverity.Information, "Already connected to " + RemoteEndpoint, extra: true);
                return;
                //throw new InvalidOperationException("Already connected to " + RemoteEndpoint);
            }
            if (syncTime.HasValue)
            {
                SyncTimeOfDay = syncTime.Value;
            }
            else
            {
                SyncTimeOfDay = Settings.SyncTimeOfDay;
            }
            if (syncWorld.HasValue)
            {
                SyncWorldState = syncWorld.Value;
            }
            else
            {
                SyncWorldState = Settings.SyncWorldState;
            }
            RemoteEndpoint = endpoint;
            listenerThread = new Thread(() =>
            {
                var GameState = FezEngine.Tools.ServiceHelper.Get<IGameStateManager>();
                void ConnectToServerInternal(out bool ConnectionSuccessful)
                {
                    LogStatus(LogSeverity.Information, $"Connecting to {endpoint} ...");
                    ConnectionSuccessful = false;
                    TcpClient tcpClient = new TcpClient(endpoint.AddressFamily);
                    tcpClient.Connect(endpoint);
                    tcpClient.NoDelay = true;
                    listening = true;
                    while (MyPlayerMetadata == null)
                    {
                        Thread.Sleep(100);
                    }
                    using (NetworkStream tcpStream = tcpClient.GetStream())
                    using (BinaryNetworkReader reader = new BinaryNetworkReader(tcpStream))
                    using (BinaryNetworkWriter writer = new BinaryNetworkWriter(tcpStream))
                    {
                        tcpStream.ReadTimeout = ReadWriteTimeout_Millis;
                        tcpStream.WriteTimeout = ReadWriteTimeout_Millis;
                        bool retransmitAppearanceRequested = false;
                        bool requestSavaData = false;
                        Stopwatch stopwatch = Stopwatch.StartNew();
                        try
                        {
                            ReadServerGameTickPacket(reader, ref retransmitAppearanceRequested);
                            WriteClientGameTickPacket(writer, MyPlayerMetadata, null, null, MyAppearance, UnknownPlayerAppearanceGuids.Keys, false, requestSavaData);
                        }
                        catch (System.IO.EndOfStreamException e)
                        {
                            throw new Exception("Could not connect to server", e);
                        }
                        LogStatus(LogSeverity.Information, $"Connection to {endpoint} successful");
                        OnConnect();
                        while (true)
                        {
                            stopwatch.Restart();
                            ReadServerGameTickPacket(reader, ref retransmitAppearanceRequested);
                            stopwatch.Stop();
                            while (stopwatch.ElapsedMilliseconds < MIN_MESSAGE_INTERVAL_MILLISECONDS && !HasUpdate && !disconnectRequested)
                            {
                                Thread.Sleep(0);
                            }
                            HasUpdate = false;
                            stopwatch.Start();
                            if (!disconnectRequested)
                            {
                                ActiveLevelState activeLevelState = null;
                                if (SyncWorldState)
                                {
                                    activeLevelState = GetCurrentLevelState();
                                }

                                SaveDataChanges saveDataUpdate = null;
                                SaveDataObserver.Update();
                                lock (SaveDataObserver.saveDataLock)
                                {
                                    if (SyncWorldState && SaveDataObserver.newChanges.HasChanges)
                                    {
                                        saveDataUpdate = SaveDataObserver.newChanges;
                                    }
                                    //transmit MyAppearance whenever its value changes 
                                    PlayerAppearance? appearance = null;
                                    if (retransmitAppearanceRequested || MyAppearanceChanged)
                                    {
                                        appearance = MyAppearance;
                                        MyAppearanceChanged = false;
                                    }
                                    if (RefetchSaveData && SyncWorldState)
                                    {
                                        requestSavaData = RefetchSaveData;
                                    }
                                    WriteClientGameTickPacket(writer, MyPlayerMetadata, saveDataUpdate, activeLevelState, appearance, UnknownPlayerAppearanceGuids.Keys, false, requestSavaData);
                                    requestSavaData = RefetchSaveData = false;
                                    SaveDataObserver.newChanges.ClearChanges();
                                }
                                ConnectionLatencyUpDown = (uint)stopwatch.Elapsed.Ticks;
                            }
                            else
                            {
                                LogStatus(LogSeverity.Information, $"Disconnecting from {RemoteEndpoint} ...");
                                //tell the server we're disconnecting
                                WriteClientGameTickPacket(writer, MyPlayerMetadata, null, null, null, new List<Guid>(0), true, false);
                                break;
                            }
                            ConnectionSuccessful = true;
                        }
                        reader.Close();
                        writer.Close();
                        tcpStream.Close();
                        tcpClient.Close();
                    }
                    LogStatus(LogSeverity.Information, $"Disconnected cleanly from {RemoteEndpoint}");
                }
                bool wasSuccessfullyConnected = false;
                long? disconnectTime = null;
                while (!disconnectRequested) // Infinite loop will allow us to retry connection
                {
                    try
                    {
                        ConnectToServerInternal(out wasSuccessfullyConnected);
                        if (wasSuccessfullyConnected)
                        {
                            break; // Successfully connected
                        }
                    }
                    //catch (EndOfStreamException e)
                    //{
                    //    FatalException = e;
                    //}
                    catch (Exception e)//Connection failed, data read error, connection terminated by server, etc.
                    {
                        LogStatus(LogSeverity.Warning, $"Lost connection to {RemoteEndpoint}. Reason: {e.Message}");
                        if (wasSuccessfullyConnected)
                        {
                            LogStatus(LogSeverity.Information, $"Attempting to reconnect to {RemoteEndpoint} ...");
                            disconnectTime = DateTime.UtcNow.Ticks;
                        }
                        else if (DateTime.UtcNow.Ticks - disconnectTime > reconnectTimeout)
                        {
                            //reconnection failed
                            LogStatus(LogSeverity.Warning, $"Failed to reconnect to {RemoteEndpoint}");
                            FatalException = e; // Record the fatal exception on failed connection attempts
                            break; // Exit the loop on persistent failures
                        }
                        else if (disconnectTime == null && !wasSuccessfullyConnected)
                        {
                            LogStatus(LogSeverity.Warning, $"Failed to connect to {endpoint}");
                            FatalException = e; // Record the fatal exception on failed connection attempts
                            break; // Exit the loop on persistent failures
                        }
                        // If previously connected, just retry
                    }
                    finally
                    {
                        listening = false;
                        Players.Clear();
                        OnDisconnect();
                    }
                }
                LogStatus(LogSeverity.Information, $"Connection with {RemoteEndpoint} terminated");
                RemoteEndpoint = null;
            })
            {
                Name = "Listener Thread"
            };
            listenerThread.Start();
        }

        /// <summary>
        /// used to tell notify the listener thread to stop
        /// </summary>
        private volatile bool disconnectRequested = false;
        public void Disconnect()
        {
            LogStatus(LogSeverity.Information, "Disconnect requested");
            this.disconnectRequested = true;//let listener thread know it should disconnect
            if (listenerThread != null && listenerThread.IsAlive)
            {
                //try to wait for child threads to stop on their own
                bool cleanExit = listenerThread.Join(ReadWriteTimeout_Millis + 1000);

                if (!cleanExit)
                {
                    LogStatus(LogSeverity.Error, "Failed to close listening thread");
                }
            }
            //ensure RemoteEndpoint is reset
            RemoteEndpoint = null;
            listenerThread = null;
            this.disconnectRequested = false;//reset for next use
            LogStatus(LogSeverity.Information, "Disconnect complete");
        }

        protected abstract ActiveLevelState GetCurrentLevelState();

        // I was told "Your Dispose implementation needs work https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/implementing-dispose#implement-the-dispose-pattern"
        // and stuff like "It technically works but is dangerous" and "always use an internal protected Dispose method" and "always call GC.SuppressFinalize(this) in the public Dispose method"
        // so I added all this extra stuff even though it technically already worked fine, so hopefully this works fine
        private bool disposed = false;
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
        protected virtual void Dispose(bool disposing)
        {
            if (!disposed)
            {
                if (disposing)
                {
                    // Dispose managed resources here
                    Disconnect();
                }

                // Dispose unmanaged resources here

                disposed = true;
            }
        }
        ~MultiplayerClientNetcode()
        {
            Dispose(false);
        }

        private volatile bool HasUpdate = false;
        public void Update()
        {
            HasUpdate = true;
            if (!listening)
            {
                return;
            }

            OnUpdate();
        }

        protected override void ProcessDisconnect(Guid puid)
        {
            try
            {
                if (puid != MyUuid && Players.TryGetValue(puid, out PlayerMetadata p))
                {
                    //DisconnectedPlayers.TryAdd(puid, DateTime.UtcNow.Ticks);
                    _ = Players.TryRemove(puid, out _);
                }
            }
            catch (InvalidOperationException) { }
            catch (KeyNotFoundException) { } //this can happen if an item is removed by another thread while this thread is iterating over the items

            //this should happen after we remove the player from the Players collection, to avoid any race conditions 
            _ = PlayerAppearances.TryRemove(puid, out _);
        }

        protected override void ProcessNewClientGuid(Guid puid)
        {
            MyUuid = puid;
            MyPlayerMetadata.Uuid = puid;
        }
    }
}