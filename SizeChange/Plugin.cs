using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Net;
using System.Threading;
using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using SizeChange.Windows;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Vector3 = FFXIVClientStructs.FFXIV.Common.Math.Vector3;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;

namespace SizeChange;

struct SCCharacterState {
    public float BaseScale;
    public long Timestamp;
    public float PreviousScale;
    public float Speed;
    public float MinScaleMultiplier;
    public float MaxScaleMultiplier;
    public bool Sync;
    public bool Enable;
    public bool OnlyActiveInCombat;
    public bool GrowFromDamage;
}

struct SCCharacterUpdate {
    public ulong ContentId;
    public long Timestamp;
    public float BaseScale;
    public float Speed;
    public float MinScaleMultiplier;
    public float MaxScaleMultiplier;
    public uint OptionField;
    public ushort PacketType;
}

enum PacketTypeEnum : ushort {
    Keepalive,
    Update
}

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IPluginLog Logger { get; private set; } = null!;
    [PluginService] internal static ITargetManager Targets { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;

    private const string CommandName_SizeChange = "/sizechange";
    private const string CommandName_Scale = "/scale";
    private const string CommandName_Grow = "/grow";
    private const string CommandName_Shrink = "/shrink";
    private const string CommandName_Speed = "/speed";
    private const string CommandName_Who = "/who";
    private const string Parameter_Enable = "enable";
    private const string Parameter_Disable = "disable";
    private const string Parameter_Panic = "panic";
    private const int MS_PER_FRAME = 33;
    private const int MAX_ADJ_PLAYERS = 99;
    private const int SIZE_VERSION = sizeof(ushort);
    private const int SIZE_PACKET_TYPE = sizeof(ushort);
    private const int SIZE_SCALE = sizeof(float);
    private const int SIZE_CONTENTID = sizeof(ulong);
    private const int SIZE_TIMESTAMP = sizeof(long);
    private const int SIZE_SPEED = sizeof(float);
    private const int SIZE_MIN_SCALE_MULT = sizeof(float);
    private const int SIZE_MAX_SCALE_MULT = sizeof(float);
    private const int SIZE_OPTIONS = sizeof(uint);
    private const int SIZE_CHARACTER_UPDATE = SIZE_SCALE + SIZE_CONTENTID + SIZE_SPEED + SIZE_MIN_SCALE_MULT + SIZE_MAX_SCALE_MULT + SIZE_OPTIONS + SIZE_TIMESTAMP;
    private const uint SYNC_BIT_VAL = 1;
    private const uint ENABLED_BIT_VAL = 2;
    private const uint GROW_FROM_DAMAGE_BIT_VAL = 4;
    private const uint ONLY_ACTIVE_IN_COMBAT_BIT_VAL = 8;
    private const uint VERSION = 2;
    private const int PORT = 7879;

    public Configuration Configuration { get; init; }
    private ConfigWindow ConfigWindow { get; init; }
    public AdjacentCharactersWindow AdjacentCharactersWindow { get; init; }

    public readonly WindowSystem WindowSystem = new("SizeChange");
    public volatile (ulong, string, bool)[] AdjacentPlayerContentIds;
    private BlockingCollection<SCCharacterUpdate> OutgoingCharacterUpdates = new BlockingCollection<SCCharacterUpdate>();
    private ConcurrentQueue<SCCharacterUpdate[]> IncomingCharacterUpdates = new ConcurrentQueue<SCCharacterUpdate[]>();
    private Dictionary<ulong, SCCharacterState> ContentIdToCharacterScaleMap = new Dictionary<ulong, SCCharacterState>();

    private UdpClient udpClient;
    private Thread udpSendThread;
    private Thread udpReceiveThread;
    private Stopwatch sendTimer;
    private volatile bool syncing = true;

    private uint lastTerritoryType = 0;
    private uint lastInstance = 0;
    private Random rnd = new Random();
    private bool lastSyncConfig = false;
    private bool panic = false;

    public Plugin()
    {
        Framework.Update += OnFrameworkUpdate;
        
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        
        ConfigWindow = new ConfigWindow(this);
        AdjacentCharactersWindow = new AdjacentCharactersWindow(this);

        WindowSystem.AddWindow(ConfigWindow);
        WindowSystem.AddWindow(AdjacentCharactersWindow);

        CommandManager.AddHandler(CommandName_SizeChange, new CommandInfo(OnCommand)
        {
            HelpMessage = "opens the SizeChange config window"
        });

        CommandManager.AddHandler(CommandName_Scale, new CommandInfo(OnCommand)
        {
            HelpMessage = "sets character's scale"
        });

        CommandManager.AddHandler(CommandName_Grow, new CommandInfo(OnCommand)
        {
            HelpMessage = "increases character's scale"
        });

        CommandManager.AddHandler(CommandName_Shrink, new CommandInfo(OnCommand)
        {
            HelpMessage = "decreases character's scale"
        });

        CommandManager.AddHandler(CommandName_Speed, new CommandInfo(OnCommand)
        {
            HelpMessage = "changes how quickly size changes happen"
        });

        CommandManager.AddHandler(CommandName_Who, new CommandInfo(OnCommand)
        {
            HelpMessage = "Display adjacent synched players"
        });
        
        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleConfigUi;

        AdjacentPlayerContentIds = new (ulong, string, bool)[0];

        udpClient = new UdpClient("sc.rpg.town", PORT);
        udpSendThread = new Thread(SendRemoteData);
        udpSendThread.IsBackground = true;
        udpReceiveThread = new Thread(ReceiveRemoteData);
        udpReceiveThread.IsBackground = true;
        sendTimer = Stopwatch.StartNew();
        syncing = true;
        udpSendThread.Start();
        udpReceiveThread.Start();
    }

    public unsafe void TargetPlayer(ulong contentId)
    {
        foreach (var actor in ObjectTable.PlayerObjects)
        {
            if (actor == null) continue;
            ulong actorContentId = ((Character*)actor.Address)->ContentId;
            if(actorContentId == contentId)
            {
                Targets.Target = actor;
            }
        }
    }

    public void UnblockPlayer(ulong contentId)
    {
        ChatGui.Print($"Allow user stub {contentId}", "SizeChange", 0xf);
        Configuration.BlockedPlayers.Remove(contentId);
        Configuration.Save();
    }

    public void BlockPlayer(ulong contentId)
    {
        ChatGui.Print($"Block user stub {contentId}", "SizeChange", 0xf);
        if(!Configuration.BlockedPlayers.Contains(contentId))
        {
            Configuration.BlockedPlayers.Add(contentId);
        }
        Configuration.Save();
    }

    public bool PlayerIsBlocked(ulong contentId)
    {
        return Configuration.BlockedPlayers.Contains(contentId);
    }

    public void ReceiveRemoteData()
    {
        byte[] buf = new byte[MAX_ADJ_PLAYERS*(SIZE_CHARACTER_UPDATE)+SIZE_VERSION];

        while (syncing)
        {
            try{
                if (!Configuration.Sync) { Thread.Sleep(100); continue; }

                int len;
                int offset = 0;
                try
                {
                    len = udpClient.Client.Receive(buf);
                }
                catch (SocketException ex) 
                {
                    Logger.Error(ex.Message); 
                    udpClient.Close();
                    udpClient = new UdpClient("sc.rpg.town", PORT);
                    continue; 
                }
                if(len < SIZE_VERSION)
                {
                    Logger.Warning("Short packet received len: {len}", len);
                    continue;
                }

                uint incomingVersion = BitConverter.ToUInt16(buf, offset);
                offset+= SIZE_VERSION;
                if(incomingVersion != VERSION)
                {
                    Logger.Error("Expected version {VERSION} got {incomingVersion}", VERSION, incomingVersion);
                    continue;
                }

                int numUpdates = (len - SIZE_VERSION)/(SIZE_CHARACTER_UPDATE);
                SCCharacterUpdate[] scaleMapping = new SCCharacterUpdate[numUpdates];
                //TODO: Change this to a block copy if this turns out to suck for performance
                for (int i = 0; i < numUpdates; i++)
                {
                    scaleMapping[i].Timestamp = BitConverter.ToInt64(buf, offset);
                    offset += SIZE_TIMESTAMP;
                    scaleMapping[i].ContentId = BitConverter.ToUInt64(buf, offset);
                    offset += SIZE_CONTENTID;
                    scaleMapping[i].BaseScale = BitConverter.ToSingle(buf, offset);
                    offset += SIZE_SCALE;
                    scaleMapping[i].Speed = BitConverter.ToSingle(buf, offset);
                    offset += SIZE_SPEED;
                    scaleMapping[i].MinScaleMultiplier = BitConverter.ToSingle(buf, offset);
                    offset += SIZE_MIN_SCALE_MULT;
                    scaleMapping[i].MaxScaleMultiplier = BitConverter.ToSingle(buf, offset);
                    offset += SIZE_MAX_SCALE_MULT;
                    scaleMapping[i].OptionField = BitConverter.ToUInt32(buf, offset);
                    offset += SIZE_OPTIONS;
                    if(Configuration.BlockedPlayers.Contains(scaleMapping[i].ContentId))
                    {
                        scaleMapping[i].BaseScale = 1;
                        scaleMapping[i].Speed = Configuration.Speed;
                        scaleMapping[i].MinScaleMultiplier = Configuration.MinScaleMultiplier;
                        scaleMapping[i].MaxScaleMultiplier = Configuration.MaxScaleMultiplier;
                        scaleMapping[i].OptionField = SYNC_BIT_VAL + (Configuration.Enable ? ENABLED_BIT_VAL : 0)
                            + (Configuration.GrowFromDamage ? GROW_FROM_DAMAGE_BIT_VAL : 0)
                            + (Configuration.OnlyActiveInCombat ? ONLY_ACTIVE_IN_COMBAT_BIT_VAL : 0);
                    }
                }

                IncomingCharacterUpdates.Enqueue(scaleMapping);
            }
            catch (ObjectDisposedException objDispExp) { Logger.Warning("receive thread ObjectDisposedException: {msg}", objDispExp.Message); }
            catch (Exception ex) { Logger.Warning("receive thread: {msg}", ex.Message); }
        }
    }

    public void SendRemoteData()
    {
        int len = SIZE_VERSION + SIZE_PACKET_TYPE + SIZE_CHARACTER_UPDATE + (MAX_ADJ_PLAYERS * SIZE_CONTENTID);
        byte[] pkt = new byte[len];

        if (!syncing) 
        {
            Logger.Warning("Not syncing.");
            return;
        }
        uint offset = 0;

        byte[] ver = BitConverter.GetBytes(VERSION);
        ver.CopyTo(pkt, offset);

        while (syncing)
        {
            try
            {
                offset = SIZE_VERSION;
                if (!Configuration.Sync) { Thread.Sleep(100); continue; }

                SCCharacterUpdate update = OutgoingCharacterUpdates.Take();
                (ulong, string, bool)[] localAdjacentPlayerContentIds = AdjacentPlayerContentIds;

                byte[] byteArray = BitConverter.GetBytes(update.PacketType);
                byteArray.CopyTo(pkt, offset);
                offset += SIZE_PACKET_TYPE;

                long epochMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                byteArray = BitConverter.GetBytes(epochMilliseconds);
                byteArray.CopyTo(pkt, offset);
                offset += SIZE_TIMESTAMP;

                byteArray = BitConverter.GetBytes(update.ContentId);
                byteArray.CopyTo(pkt, offset);
                offset += SIZE_CONTENTID;

                byteArray = BitConverter.GetBytes(update.BaseScale);
                byteArray.CopyTo(pkt, offset);
                offset += SIZE_SCALE;

                byteArray = BitConverter.GetBytes(update.Speed);
                byteArray.CopyTo(pkt, offset);
                offset += SIZE_SPEED;

                byteArray = BitConverter.GetBytes(update.MinScaleMultiplier);
                byteArray.CopyTo(pkt, offset);
                offset += SIZE_MIN_SCALE_MULT;

                byteArray = BitConverter.GetBytes(update.MaxScaleMultiplier);
                byteArray.CopyTo(pkt, offset);
                offset += SIZE_MAX_SCALE_MULT;

                uint sync = update.OptionField & SYNC_BIT_VAL;
                byteArray = BitConverter.GetBytes(update.OptionField);
                byteArray.CopyTo(pkt, offset);
                offset += SIZE_OPTIONS;

                foreach((ulong id, string name, bool sync) adjPlayerContentId in localAdjacentPlayerContentIds)
                {
                    byteArray = BitConverter.GetBytes(adjPlayerContentId.id);
                    byteArray.CopyTo(pkt, offset);
                    offset += SIZE_CONTENTID;
                }

                udpClient.Send(pkt, len);
            }
            catch (ObjectDisposedException ex) 
            { 
                Logger.Warning(ex.Message);
            }
            catch (SocketException ex) 
            {
                Logger.Warning(ex.Message);
                udpClient.Close();
                udpClient = new UdpClient("sc.rpg.town", PORT);
            }
            catch (Exception ex) { Logger.Warning("send thread: {msg}", ex.Message); }
        }
    }

    public void Dispose()
    {
        syncing = false;
        udpReceiveThread.Join(1000);
        udpSendThread.Join(1000);
        udpClient.Close();
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        
        WindowSystem.RemoveAllWindows();

        ConfigWindow.Dispose();

        CommandManager.RemoveHandler(CommandName_SizeChange);
        CommandManager.RemoveHandler(CommandName_Scale);
        CommandManager.RemoveHandler(CommandName_Grow);
        CommandManager.RemoveHandler(CommandName_Shrink);
        CommandManager.RemoveHandler(CommandName_Speed);
    }

    private unsafe void OnCommand(string command, string args)
    {
        if(command == CommandName_SizeChange)
        {
            if(args == "")
            {
                ConfigWindow.Toggle();
                ChatGui.Print($"Commands:", "SizeChange", 0xf);
                ChatGui.Print($"/grow <min> [max] [limit]", "SizeChange", 0xf);
                ChatGui.Print($"/shrink <min> [max] [limit]", "SizeChange", 0xf);
                ChatGui.Print($"/scale <min> [max]", "SizeChange", 0xf);
                ChatGui.Print($"/speed <val>", "SizeChange", 0xf);
                ChatGui.Print($"/sizechange panic  (immediately disables all sizechange scale changes)", "SizeChange", 0xf);
                ChatGui.Print($"/who (open nearby characters list)", "SizeChange", 0xf);
                ChatGui.Print($"/sizechange (display this help text and open the SizeChange config window", "SizeChange", 0xf);
            }
            if(args == Parameter_Enable)
            {
                Configuration.Enable = true;
            }
            if(args == Parameter_Disable)
            {
                Configuration.Enable = false;
            }
            if(args == Parameter_Panic)
            {
                ChatGui.Print($"Panic", "SizeChange", 0xf);
                panic = !panic;
                ChatGui.Print($"Panic is now {panic}", "SizeChange", 0xd);
            }
        }

        if(command == CommandName_Scale || command == CommandName_Shrink || command == CommandName_Grow)
        {
            char[] charSeparators = new char[] { ' ' };
            string[] space_separated_args = args.Split(charSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if(space_separated_args.Length == 0)
            {
                ChatGui.Print($"/scale <min> [max]. Sets you to a targe scale. With the optional \"max\" you will be a random scale between min and max.", "SizeChange", 0xf);
                ChatGui.Print($"/grow <min> [max] [limit]. Grows you by a percentage. The optional parameters set a maximum percentage to grow and optional max total scale", "SizeChange", 0xf);
                ChatGui.Print($"/shrink <min> [max] [limit]. Shrinks you by a percentage. The optional parameters set a maximum percentage to shrink and optional min total scale.", "SizeChange", 0xf);
            }
            Character* actor = GetCurrentActor();
            if (actor != null) 
            {
                if (ContentIdToCharacterScaleMap.TryGetValue(actor->ContentId, out var charState))
                {
                    if(space_separated_args.Length == 1)
                    {
                        float from_arg;
                        if(float.TryParse(args, out from_arg))
                        {
                            from_arg = Math.Abs(from_arg);
                            
                            if(command == CommandName_Scale)
                            {
                                UpdatePlayerScale(actor, from_arg);
                            }
                            else if(command == CommandName_Shrink)
                            {
                                UpdatePlayerScale(actor, charState.BaseScale/(1.0f + (from_arg/100.0f)));
                            }
                            else if(command == CommandName_Grow)
                            {
                                UpdatePlayerScale(actor, charState.BaseScale*(1.0f + (from_arg/100.0f)));
                            }
                        }
                    }
                    else if(space_separated_args.Length == 2)
                    {
                        float min_from_arg;
                        float max_from_arg;
                        if(float.TryParse(space_separated_args[0], out min_from_arg) && float.TryParse(space_separated_args[1], out max_from_arg))
                        {
                            min_from_arg = Math.Abs(min_from_arg);
                            max_from_arg = Math.Abs(max_from_arg);
                            float from_random_range = rnd.NextSingle() * (max_from_arg - min_from_arg) + min_from_arg;

                            if(command == CommandName_Scale)
                            {
                                UpdatePlayerScale(actor, from_random_range);
                            }
                            else if(command == CommandName_Shrink)
                            {
                                UpdatePlayerScale(actor, charState.BaseScale/(1.0f + (from_random_range/100.0f)));
                            }
                            else if(command == CommandName_Grow)
                            {
                                UpdatePlayerScale(actor, charState.BaseScale*(1.0f + (from_random_range/100.0f)));
                            }
                        
                        }
                        else
                        {
                            ChatGui.Print($"/scale <min> [max]. Sets you to a targe scale. With the optional \"max\" you will be a random scale between min and max.", "SizeChange", 0xf);
                            ChatGui.Print($"/grow <min> [max] [limit]. Grows you by a percentage. The optional parameters set a maximum percentage to grow and optional max total scale", "SizeChange", 0xf);
                            ChatGui.Print($"/shrink <min> [max] [limit]. Shrinks you by a percentage. The optional parameters set a maximum percentage to shrink and optional min total scale.", "SizeChange", 0xf);
                            ChatGui.Print($"Invalid command entered {command} {args}. Could not parse arguments.");
                            return;
                        }
                    }
                    else if(space_separated_args.Length == 3)
                    {
                        float min_from_arg;
                        float max_from_arg;
                        float scale_limit;
                        if(float.TryParse(space_separated_args[0], out min_from_arg) && float.TryParse(space_separated_args[1], out max_from_arg) && float.TryParse(space_separated_args[2], out scale_limit))
                        {
                            min_from_arg = Math.Abs(min_from_arg);
                            max_from_arg = Math.Abs(max_from_arg);
                            float from_random_range = rnd.NextSingle() * (max_from_arg - min_from_arg) + min_from_arg;

                            if(command == CommandName_Scale)
                            {
                                ChatGui.Print($"Invalid command entered {command} {args}. Scale limit doesn't make sense for scale command.");
                            }
                            else if(command == CommandName_Shrink)
                            {
                                float final_scale = charState.BaseScale/(1.0f + (from_random_range/100.0f));
                                final_scale = Math.Clamp(final_scale, scale_limit, float.PositiveInfinity);
                                UpdatePlayerScale(actor, final_scale);
                            }
                            else if(command == CommandName_Grow)
                            {
                                float final_scale =  charState.BaseScale*(1.0f + (from_random_range/100.0f));
                                final_scale = Math.Clamp(final_scale, 0, scale_limit);
                                UpdatePlayerScale(actor, final_scale);
                            }
                        
                        }
                        else
                        {
                            ChatGui.Print($"/scale <min> [max]. Sets you to a targe scale. With the optional \"max\" you will be a random scale between min and max.", "SizeChange", 0xf);
                            ChatGui.Print($"/grow <min> [max] [limit]. Grows you by a percentage. The optional parameters set a maximum percentage to grow and optional max total scale", "SizeChange", 0xf);
                            ChatGui.Print($"/shrink <min> [max] [limit]. Shrinks you by a percentage. The optional parameters set a maximum percentage to shrink and optional min total scale.", "SizeChange", 0xf);
                            ChatGui.Print($"Invalid command entered {command} {args}. Could not parse arguments.");
                            return;
                        }
                    }
                    else
                    {
                        ChatGui.Print($"/scale <min> [max]. Sets you to a targe scale. With the optional \"max\" you will be a random scale between min and max.", "SizeChange", 0xf);
                        ChatGui.Print($"/grow <min> [max] [limit]. Grows you by a percentage. The optional parameters set a maximum percentage to grow and optional max total scale", "SizeChange", 0xf);
                        ChatGui.Print($"/shrink <min> [max] [limit]. Shrinks you by a percentage. The optional parameters set a maximum percentage to shrink and optional min total scale.", "SizeChange", 0xf);
                        ChatGui.Print($"Invalid command entered. Expected between one and three parameters, got {space_separated_args.Length}. {command} {args}");
                        return;
                    }
                }
            }
        }
        if(command == CommandName_Speed)
        {
            float from_arg;
            if(float.TryParse(args, out from_arg))
            {
                from_arg = Math.Abs(from_arg);
                from_arg = Math.Clamp(from_arg, ConfigWindow.MINIMUM_SPEED, 25.0f);
                Configuration.Speed = from_arg / 100.0f;
            }
        }

        if(command == CommandName_Who)
        {
            AdjacentCharactersWindow.Toggle();
        }

        if(Configuration.Sync)
        {
            QueuePlayerSettingsUpdate((ushort)PacketTypeEnum.Update);
        }
    }

    private unsafe void QueuePlayerSettingsUpdate(ushort packetType)
    {
        var player = ObjectTable.LocalPlayer;
        if(player == null)
        {
            Logger.Warning("Unable to update scale because player was not found in object table");
            return;
        }

        if(ClientState.IsGPosing)
        {
            return;
        }
        Character* actor = (Character*)(player.Address);
        if (actor != null) 
        {
            if (ContentIdToCharacterScaleMap.TryGetValue(actor->ContentId, out var charState))
            {
                SCCharacterUpdate update = new SCCharacterUpdate();
                update.PacketType = packetType;
                update.ContentId = actor->ContentId;
                update.BaseScale = charState.BaseScale;
                update.Speed = Configuration.Speed;
                update.MinScaleMultiplier = Configuration.MinScaleMultiplier;
                update.MaxScaleMultiplier = Configuration.MaxScaleMultiplier;
                update.OptionField = (Configuration.Sync ? SYNC_BIT_VAL:0) 
                + (Configuration.Enable ? ENABLED_BIT_VAL : 0) 
                + (Configuration.GrowFromDamage ? GROW_FROM_DAMAGE_BIT_VAL : 0)
                + (Configuration.OnlyActiveInCombat ? ONLY_ACTIVE_IN_COMBAT_BIT_VAL : 0);

                OutgoingCharacterUpdates.Add(update);
            }
        }
    }

    private unsafe void UpdatePlayerScale(Character* actor, float scale)
    {
        if (actor != null) 
        {
            SCCharacterState charState;
            if(ContentIdToCharacterScaleMap.ContainsKey(actor->ContentId))
            {
                charState = ContentIdToCharacterScaleMap[actor->ContentId];
            }
            else
            {
                charState = new SCCharacterState();
                CopyConfigToCharState(ref charState);
            }

            charState.BaseScale = scale;
            
            var draw = (CharacterBase*)actor->DrawObject;
            var currentScale = draw->Scale.Y;
            charState.PreviousScale = currentScale;

            ContentIdToCharacterScaleMap[actor->ContentId] = charState;
            ChatGui.Print($"Scale updated to {scale:G6}", "SizeChange", 0xf);
        }
    }
    
    private unsafe void OnFrameworkUpdate(IFramework framework)
    {
        bool disable = (ClientState.IsPvP || !Configuration.Enable|| (Configuration.OnlyActiveInCombat && !Condition[ConditionFlag.InCombat]));
        var player = ObjectTable.LocalPlayer;
        if (player == null)
        {
            return;
        }
        Character* currentActor = GetCurrentActor();
        if (currentActor == null) return;
        (ulong, string, bool)[] tempAdjacentContentIds = new (ulong, string, bool)[MAX_ADJ_PLAYERS];

        uint currentTerritoryType = ClientState.TerritoryType;
        uint currentInstance = ClientState.Instance;

        //TODO: Find some way to combine this with GetCurrentActor. The problem is the ObjectTable.PlayerObjects list doesn't
        //contain gpose actors so I might need to split out AdjustScale into separate cases - the loop below and 
        //a single call if gposing. Not ideal, but maybe future me can figure it out.
        ulong localId = ((Character*)player.Address)->ContentId;
        while(IncomingCharacterUpdates.TryDequeue(out SCCharacterUpdate[]? remoteCharStateArray))
        {
            foreach (SCCharacterUpdate remoteCharState in remoteCharStateArray)
            {
                if(localId == remoteCharState.ContentId) continue;

                if (!ContentIdToCharacterScaleMap.TryGetValue(remoteCharState.ContentId, out var charState))
                {
                    charState = new SCCharacterState { PreviousScale = 1.0f, Timestamp = 0};
                }

                if(charState.Timestamp <= remoteCharState.Timestamp)
                {
                    charState.BaseScale = remoteCharState.BaseScale;
                    charState.Speed = remoteCharState.Speed;
                    charState.MinScaleMultiplier = remoteCharState.MinScaleMultiplier;
                    charState.MaxScaleMultiplier = remoteCharState.MaxScaleMultiplier;
                    charState.Sync = (remoteCharState.OptionField & SYNC_BIT_VAL) != 0;
                    charState.Enable = (remoteCharState.OptionField & ENABLED_BIT_VAL) != 0;
                    charState.OnlyActiveInCombat = (remoteCharState.OptionField & ONLY_ACTIVE_IN_COMBAT_BIT_VAL) != 0;
                    charState.GrowFromDamage = (remoteCharState.OptionField & GROW_FROM_DAMAGE_BIT_VAL) != 0;
                    charState.Timestamp = remoteCharState.Timestamp;
                    ContentIdToCharacterScaleMap[remoteCharState.ContentId] = charState;
                }
                else
                {
                    long remoteTimestamp = remoteCharState.Timestamp;
                    long charStateTimestamp = charState.Timestamp;
                    Logger.Info("Update skipped because {remoteTimestamp} is older than {charStateTimestamp}", remoteTimestamp, charStateTimestamp);
                }
            }
        }

        int i = 0;
        foreach (var actor in ObjectTable.PlayerObjects)
        {
            if (actor == null) continue;
            ulong actorContentId = ((Character*)actor.Address)->ContentId;
            string name = ((Character*)actor.Address)->NameString;
            bool isLocalPlayer = localId == actorContentId;

            if(isLocalPlayer)
            {
                //Zone changed. Keep previous scale.
                if(currentTerritoryType != lastTerritoryType || currentInstance != lastInstance)
                {
                    if (ContentIdToCharacterScaleMap.TryGetValue(actorContentId, out var charState))
                    {
                        var draw = ((Character*)actor.Address)->DrawObject;
                        if(draw != null)
                        {
                            lastTerritoryType = currentTerritoryType;
                            lastInstance = currentInstance;
                            draw->Scale.Y = charState.PreviousScale;
                            ((Character*)actor.Address)->Scale = charState.PreviousScale;
                        }
                    }
                }
            }
            else
            {
                bool sync = false;
                //TODO: At some point I should pull the character scale map stuff out of AdjustScale. 
                //When I do, this TryGet should also go away. 
                if(ContentIdToCharacterScaleMap.TryGetValue(actorContentId, out var charState))
                {
                    sync = charState.Sync;
                }
                tempAdjacentContentIds[i] = (actorContentId, name, sync);
                i++;
            }
            AdjustScale((Character*)actor.Address, isLocalPlayer);
        }
        AdjacentPlayerContentIds = tempAdjacentContentIds;

        if(Configuration.Sync != lastSyncConfig || (Configuration.Sync && sendTimer.ElapsedMilliseconds > 5000))
        {
            QueuePlayerSettingsUpdate((ushort)PacketTypeEnum.Keepalive);
            lastSyncConfig = Configuration.Sync;
            sendTimer.Restart();
        }
        //So this is real stupid but it should work. The functionality of this plugin requires that it update after anything else that might set the scale
        //This should ensure that without costing too much performance, and as an added bonus I don't actually have to handle any IPC nonsense with Customize+
        //which seems like a complete nightmare. 
        Framework.Update -= OnFrameworkUpdate;
        Framework.Update += OnFrameworkUpdate;
    }

    private void CopyConfigToCharState(ref SCCharacterState charState)
    {
        charState.Enable = Configuration.Enable;
        charState.GrowFromDamage = Configuration.GrowFromDamage;
        charState.MinScaleMultiplier = Configuration.MinScaleMultiplier;
        charState.MaxScaleMultiplier = Configuration.MaxScaleMultiplier;
        charState.Speed = Configuration.Speed;
    }

    private unsafe Character* GetCurrentActor()
    {
        if(ClientState.IsGPosing && Targets.GPoseTarget != null)
        {
            return (Character*)Targets.GPoseTarget.Address;
        }
        else
        {
            var player = ObjectTable.LocalPlayer;
            if(player == null)
            {
                Logger.Warning("Player was not found in object table");
                return null;
            }
            return (Character*)(player.Address);
        }
    }

    // find the actor's health and shield value and uses that to adjust the model's scale
    public unsafe void AdjustScale(Character* actor, bool isLocalPlayer)
    {
        if(isLocalPlayer)
        {
            actor = GetCurrentActor();
        }

        if (actor == null) return;

        var draw = (CharacterBase*)actor->DrawObject;

        float maxhp = actor->MaxHealth;
        float shield = (actor->ShieldValue / 100f) * maxhp;
        float health = actor->Health + shield;
        float hpRatio = health / maxhp;
        if (draw != null)
        {
            float scale = draw->Scale.Y;
            
            float previousScale = scale;
            SCCharacterState charState;
            if(ContentIdToCharacterScaleMap.ContainsKey(actor->ContentId))
            {
                charState = ContentIdToCharacterScaleMap[actor->ContentId];
                previousScale = charState.PreviousScale;
                if(isLocalPlayer)
                {
                    CopyConfigToCharState(ref charState);
                }
                else if(!Configuration.Sync || !charState.Sync)
                {
                    charState.BaseScale = 1.0f;
                    charState.Sync = false;
                    CopyConfigToCharState(ref charState);
                }
            }
            else
            {
                charState = new SCCharacterState();
                charState.BaseScale = 1.0f;
                charState.Sync = false;
                CopyConfigToCharState(ref charState);
            }

            if ((!charState.Sync || isLocalPlayer) && previousScale != scale)
            {
                Logger.Warning("Hit the case where it looks like something modified scale externally. previousScale is {previousScale} and current scale is {scale}", previousScale, scale);
                charState.BaseScale = scale;
                if(ClientState.IsGPosing)
                {
                    previousScale = scale;
                }
            }

            float targetScale = (!charState.Enable || ClientState.IsGPosing || (!isLocalPlayer && (!charState.Sync && !Configuration.AlterAnyone))) ? charState.BaseScale : charState.GrowFromDamage ? 
            Math.Clamp(charState.MaxScaleMultiplier - (charState.MaxScaleMultiplier * hpRatio), charState.MinScaleMultiplier, charState.MaxScaleMultiplier)*charState.BaseScale : 
            Math.Clamp(hpRatio, charState.MinScaleMultiplier, float.PositiveInfinity)*charState.BaseScale;

            scale = float.Lerp(previousScale, targetScale, charState.Speed);
            if(panic)
            {
                scale = 1.0f;
                Logger.Info("Setting all scales to 1");
            }
            
            draw->Scale = new Vector3(scale, scale, scale);

            actor->Scale = scale;
            charState.PreviousScale = scale;

            ContentIdToCharacterScaleMap[actor->ContentId] = charState;
            /*var mount = actor->Mount.MountObject;
            if(mount != null)
            {
                var mountDraw = (CharacterBase*) mount->DrawObject;
                if(mountDraw != null)
                {
                    mountDraw->Scale = new Vector3(scale, scale, scale);
                }
            }*/
        }
    }
    
    public void ToggleConfigUi() => ConfigWindow.Toggle();
}
