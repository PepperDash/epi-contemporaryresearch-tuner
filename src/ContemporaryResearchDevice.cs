using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Bridges;
using Newtonsoft.Json;
using PepperDash.Essentials.Core.Config;
using Crestron.SimplSharpPro.DeviceSupport;
using PepperDash.Essentials.Core.DeviceInfo;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Core.Presets;
using PepperDash.Core.Logging;
using static PepperDash.Essentials.Plugins.ContemporaryResearch.Tuner.ContemporaryResearchProtocol;

namespace PepperDash.Essentials.Plugins.ContemporaryResearch.Tuner
{
    public class ContemporaryResearchDevice : EssentialsBridgeableDevice, ICommunicationMonitor, ISetTopBoxControls, IHasPowerControlWithFeedback, IDeviceInfoProvider, ITvPresetsProvider, IBasicVolumeWithFeedbackAdvanced, IRoutingSource

    {


        DeviceConfig _dc;

        private Properties _props;

        public IBasicCommunication Communication { get; private set; }
        public CommunicationGather PortGather { get; private set; }
        public StatusMonitorBase CommunicationMonitor { get; private set; }

        public BoolFeedback IsOnlineFeedback { get; private set; }

        public StringFeedback MakeFeedback { get; private set; }
        public StringFeedback ModelFeedback { get; private set; } 

        public readonly Dictionary<string, Action<string>> StringParse;

        private string UnitId { get; set; }

        public const string Make = "Contemporary Research";
        public string Model { get; private set; }

        public BoolFeedback PowerStatusFeedback { get; private set; }

        public BoolFeedback MuteFeedback { get; private set; }
        public IntFeedback VolumeLevelFeedback { get; private set; }
        private bool _muted;
        private int _volumeLevel;
        private int _rawVolumeLevel;

        public BoolFeedback PowerIsOnFeedback { get { return PowerStatusFeedback; } }
        private bool _PowerStatus { get; set; }
        private bool PowerStatus
        {
            get
            {
                return _PowerStatus;
            }
            set
            {
                _PowerStatus = value;
                PowerStatusFeedback.FireUpdate();
            }
        }

        public ContemporaryResearchDevice(string key, string name, IBasicCommunication comm, DeviceConfig dc)
            : base(key, name)
        {
            _dc = dc;

            _props = JsonConvert.DeserializeObject<Properties>(dc.Properties.ToString());
            this.LogInformation("Made it to device constructor");

            UnitId = NormalizeUnitId(_props.unitId);

            PowerStatusFeedback = new BoolFeedback(() => PowerStatus);
            MuteFeedback = new BoolFeedback(() => _muted);
            VolumeLevelFeedback = new IntFeedback(() => _volumeLevel);
            MakeFeedback = new StringFeedback(() => Make);
            ModelFeedback = new StringFeedback(() => Model);

            StringParse = new Dictionary<string, Action<string>>
            {
                {ResponsePrefix(UnitId, "T"), ParseStatusResponse},
                {ResponsePrefix(UnitId, "V"), ParseAudioResponse},
                {ResponsePrefix(UnitId, "IP"), ParseNetworkResponse},
                // the manual shows the IP query answered with "$MAC=..." and "$IP=..." lines
                {"$MAC=", ParseNetworkResponse},
                {"$IP=", ParseNetworkResponse},
                {ResponsePrefix(UnitId, "ID"), ParseDeviceInfoResponse},
            };
			
            Communication = comm;

            // Always build the presets model so the Mobile Control presets messenger never sees a null TvPresets;
            // the list is empty unless "presetsList" is configured
            LoadPresets(_props.presetsList ?? string.Empty);

            var socket = comm as ISocketStatus;
            if (socket != null)
                socket.ConnectionChange += socket_ConnectionChange;
            

            PortGather = new CommunicationGather(Communication, "\x0A");
            PortGather.LineReceived += this.Port_LineReceived;
			
            // Custom monitoring, will check the heartbeat tracker count every 20s and reset. Heartbeat sbould be coming in every 20s if subscriptions are valid
            CommunicationMonitor = new GenericCommunicationMonitor(this, Communication, 20000, 120000, 300000, Poll);

            IsOnlineFeedback = CommunicationMonitor.IsOnlineFeedback;

            DeviceManager.AddDevice(CommunicationMonitor);

            AnyOut = new RoutingOutputPort(RoutingPortNames.AnyOut, eRoutingSignalType.Audio | eRoutingSignalType.Video, eRoutingPortConnectionType.None, null, this);
            OutputPorts = new RoutingPortCollection<RoutingOutputPort> { AnyOut };
		}

        protected override bool CustomActivate()
        {
			// base registers the Mobile Control messengers, so run it first in case connecting throws
			var result = base.CustomActivate();

			Communication.Connect();
			CommunicationMonitor.Start();

			return result;
        }

        private string BuildCommand(string command, string parameter)
        {
            return ContemporaryResearchProtocol.BuildCommand(UnitId, command, parameter);
        }

        private string BuildCommand(string command)
        {
            return ContemporaryResearchProtocol.BuildCommand(UnitId, command);
        }

        void socket_ConnectionChange(object sender, GenericSocketStatusChageEventArgs e)
        {
            this.LogVerbose("Socket Status Change: {status}", e.Client.ClientStatus.ToString());

            if (e.Client.IsConnected)
            {

            }
            else if (!e.Client.IsConnected)
            {

            }
        }

        void Port_LineReceived(object dev, GenericCommMethodReceiveTextArgs args)
        {
            var data = args.Text;
            this.LogVerbose("RX : '{data}'", data);
            if (string.IsNullOrEmpty(data)) return;

            foreach (var entry in StringParse)
            {
                if (!data.StartsWith(entry.Key, StringComparison.Ordinal)) continue;
                entry.Value.Invoke(data);
                return;
            }
        }

        private void ParseStatusResponse(string data)
        {
            bool powerOn;
            string channel;
            if (TryParseStatus(data, out powerOn, out channel))
                PowerStatus = powerOn;

            // only ask for network/device info until we have it
            if (DeviceInfo == null || string.IsNullOrEmpty(DeviceInfo.IpAddress))
                Communication.SendText(BuildCommand(CmdPollIp));
        }

        private void ParseAudioResponse(string data)
        {
            int percent;
            bool muted;
            if (!TryParseAudio(data, out percent, out muted)) return;

            _rawVolumeLevel = percent;
            _volumeLevel = PercentToEssentials(percent);
            VolumeLevelFeedback.FireUpdate();
            _muted = muted;
            MuteFeedback.FireUpdate();
        }

        private void ParseNetworkResponse(string data)
        {
            string ip, mac;
            if (!TryParseNetwork(data, out ip, out mac))
            {
                this.LogDebug("Unable to parse network response: {data}", data);
                return;
            }

            if (DeviceInfo == null) DeviceInfo = new DeviceInfo();
            if (mac != null) DeviceInfo.MacAddress = mac;
            if (ip != null) DeviceInfo.IpAddress = ip;
            OnDeviceInfoChanged();

            if (string.IsNullOrEmpty(DeviceInfo.FirmwareVersion))
                Communication.SendText(BuildCommand(CmdPollInfo));
        }

        private void ParseDeviceInfoResponse(string data)
        {
            string model, firmware;
            if (!TryParseInfo(data, UnitId, out model, out firmware)) return;

            Model = model;
            ModelFeedback.FireUpdate();
            MakeFeedback.FireUpdate();
            if (firmware == null) return;
            if (DeviceInfo == null) DeviceInfo = new DeviceInfo();
            DeviceInfo.FirmwareVersion = firmware;
            OnDeviceInfoChanged();
        }

        void OnDeviceInfoChanged()
        {
            var handler = DeviceInfoChanged;
            if (handler == null) return;
            handler.Invoke(this, (new DeviceInfoEventArgs(DeviceInfo)));
        }
		

        #region IBridge Members

        public override void LinkToApi(BasicTriList trilist, uint joinStart, string joinMapKey, EiscApiAdvanced bridge)
        {
            {
                var joinMap = new ContemporaryResearchJoinMap(joinStart);
				// This adds the join map to the collection on the bridge
				if (bridge != null)
				{
					bridge.AddJoinMap(Key, joinMap);
				}

				var joinMapSerialized = JoinMapHelper.TryGetJoinMapAdvancedForDevice(joinMapKey);
				if (joinMapSerialized != null)
				{
					joinMap.SetCustomJoinData(joinMapSerialized);
				}	
				
                this.LogDebug("Linking to Trilist '{trilistId}'", trilist.ID.ToString("X"));
				this.LogInformation("Linking to SetTopBox: {name}", Name);

                CommunicationMonitor.IsOnlineFeedback.LinkInputSig(trilist.BooleanInput[joinMap.IsOnline.JoinNumber]);
	
                trilist.StringInput[joinMap.Name.JoinNumber].StringValue = Name;

                PowerStatusFeedback.LinkInputSig(trilist.BooleanInput[joinMap.PowerIsOn.JoinNumber]);
                MakeFeedback.LinkInputSig(trilist.StringInput[joinMap.Make.JoinNumber]);
                ModelFeedback.LinkInputSig(trilist.StringInput[joinMap.Model.JoinNumber]);

                // capability flags and device info are pushed on link, on device-info change and whenever the EISC comes online
                Action updateStatic = () =>
                {
                    trilist.BooleanInput[joinMap.HasDpad.JoinNumber].BoolValue = HasDpad;
                    trilist.BooleanInput[joinMap.HasNumeric.JoinNumber].BoolValue = HasNumeric;
                    trilist.BooleanInput[joinMap.HasDvr.JoinNumber].BoolValue = HasDvr;
                    trilist.BooleanInput[joinMap.HasPresets.JoinNumber].BoolValue = HasPresets;
                    trilist.StringInput[joinMap.IpAddress.JoinNumber].StringValue = DeviceInfo != null ? DeviceInfo.IpAddress ?? string.Empty : string.Empty;
                    trilist.StringInput[joinMap.MacAddress.JoinNumber].StringValue = DeviceInfo != null ? DeviceInfo.MacAddress ?? string.Empty : string.Empty;
                    trilist.StringInput[joinMap.FirmwareVersion.JoinNumber].StringValue = DeviceInfo != null ? DeviceInfo.FirmwareVersion ?? string.Empty : string.Empty;
                };
                updateStatic();
                DeviceInfoChanged += (d, a) => updateStatic();
                // HasPresets changes when presets are loaded or edited, so refresh the capability flags then too
                PresetsChanged += (s, a) => updateStatic();
                trilist.OnlineStatusChange += (d, a) =>
                {
                    if (!a.DeviceOnLine) return;
                    updateStatic();
                    trilist.BooleanInput[joinMap.PowerIsOn.JoinNumber].BoolValue = PowerStatus;
                    trilist.StringInput[joinMap.Make.JoinNumber].StringValue = Make;
                    trilist.StringInput[joinMap.Model.JoinNumber].StringValue = Model ?? string.Empty;
                };

                trilist.SetBoolSigAction(joinMap.PowerOn.JoinNumber, PowerOn);
                trilist.SetBoolSigAction(joinMap.PowerOff.JoinNumber, PowerOff);
                trilist.SetBoolSigAction(joinMap.PowerToggle.JoinNumber, PowerToggle);

                trilist.SetBoolSigAction(joinMap.Up.JoinNumber, Up);
                trilist.SetBoolSigAction(joinMap.Down.JoinNumber, Down);
                trilist.SetBoolSigAction(joinMap.Left.JoinNumber, Left);
                trilist.SetBoolSigAction(joinMap.Right.JoinNumber, Right);
                trilist.SetBoolSigAction(joinMap.Select.JoinNumber, Select);
                trilist.SetBoolSigAction(joinMap.Menu.JoinNumber, Menu);
                trilist.SetBoolSigAction(joinMap.Exit.JoinNumber, Exit);

                trilist.SetBoolSigAction(joinMap.ChannelUp.JoinNumber, ChannelUp);
                trilist.SetBoolSigAction(joinMap.ChannelDown.JoinNumber, ChannelDown);
                trilist.SetBoolSigAction(joinMap.LastChannel.JoinNumber, LastChannel);
                trilist.SetBoolSigAction(joinMap.Guide.JoinNumber, Guide);
                trilist.SetBoolSigAction(joinMap.Info.JoinNumber, Info);

                trilist.SetBoolSigAction(joinMap.Digit0.JoinNumber, Digit0);
                trilist.SetBoolSigAction(joinMap.Digit1.JoinNumber, Digit1);
                trilist.SetBoolSigAction(joinMap.Digit2.JoinNumber, Digit2);
                trilist.SetBoolSigAction(joinMap.Digit3.JoinNumber, Digit3);
                trilist.SetBoolSigAction(joinMap.Digit4.JoinNumber, Digit4);
                trilist.SetBoolSigAction(joinMap.Digit5.JoinNumber, Digit5);
                trilist.SetBoolSigAction(joinMap.Digit6.JoinNumber, Digit6);
                trilist.SetBoolSigAction(joinMap.Digit7.JoinNumber, Digit7);
                trilist.SetBoolSigAction(joinMap.Digit8.JoinNumber, Digit8);
                trilist.SetBoolSigAction(joinMap.Digit9.JoinNumber, Digit9);
                trilist.SetBoolSigAction(joinMap.Dash.JoinNumber, Dash);
                trilist.SetBoolSigAction(joinMap.KeypadEnter.JoinNumber, KeypadEnter);
            }
        }

        #endregion

        #region ISetTopBoxControls Members

        private void LogUnsupported(string command)
        {
            this.LogDebug("{command} is not supported by the Contemporary Research tuner", command);
        }

        public void DvrList(bool pressRelease)
        {
            LogUnsupported("DvrList");
        }

        public bool HasDpad
        {
            get { return true; }
        }

        public bool HasDvr
        {
            get { return false; }
        }

        public bool HasNumeric
        {
            get { return true; }
        }

        public bool HasPresets
        {
            get { return TvPresets != null && TvPresets.Count > 0; }
        }

        public PepperDash.Essentials.Core.Presets.DevicePresetsModel PresetsModel
        {
            get { return TvPresets; }
        }

        public void Replay(bool pressRelease)
        {
            LogUnsupported("Replay");
        }

        #endregion

        #region IChannel Members

        public void ChannelDown(bool pressRelease)
        {
            if (pressRelease)
                Communication.SendText(BuildCommand(CmdChanDn));
        }

        public void ChannelUp(bool pressRelease)
        {
			if (pressRelease)

				Communication.SendText(BuildCommand(CmdChanUp));
        }

        public void Exit(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamExit));
        }

        public void Guide(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamGuide));
        }

        public void Info(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamInfo));
        }

        public void LastChannel(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdChanLast));
        }

        #endregion

        public void PowerOn()
        {
            Communication.SendText(BuildCommand(CmdPwrOn));
        }

        public void PowerOff()
        {
            Communication.SendText(BuildCommand(CmdPwrOff));
        }

        public void PowerToggle()
        {
            if (PowerStatus)
                PowerOff();
            else
                PowerOn();
        }

        public void PowerOn(bool pressRelease)
        {
            if (pressRelease) PowerOn();
        }

        public void PowerOff(bool pressRelease)
        {
            if (pressRelease) PowerOff();
        }

        public void PowerToggle(bool pressRelease)
        {
            if (pressRelease) PowerToggle();
        }

        #region IColor Members

        public void Blue(bool pressRelease)
        {
            LogUnsupported("Blue");
        }

        public void Green(bool pressRelease)
        {
            LogUnsupported("Green");
        }

        public void Red(bool pressRelease)
        {
            LogUnsupported("Red");
        }

        public void Yellow(bool pressRelease)
        {
            LogUnsupported("Yellow");
        }

        #endregion

        #region IDPad Members

        public void Down(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDn));
        }

        public void Left(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamLt));
        }

        public void Menu(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamMenu));
        }

        public void Right(bool pressRelease)
        {
            if (pressRelease)
                Communication.SendText(BuildCommand(CmdKeyEmu, ParamRt));
        }

        public void Select(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDpEnter));
        }

        public void Up(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamUp));
        }

        #endregion

        #region ISetTopBoxNumericKeypad Members

        public void Dash(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDash));
        }

        public void KeypadEnter(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamKpEnter));
        }

        #endregion

        #region INumericKeypad Members

        public void Digit0(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit0));
        }

        public void Digit1(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit1));
        }

        public void Digit2(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit2));
        }

        public void Digit3(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit3));
        }

        public void Digit4(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit4));
        }

        public void Digit5(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit5));
        }

        public void Digit6(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit6));
        }

        public void Digit7(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit7));
        }

        public void Digit8(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit8));
        }

        public void Digit9(bool pressRelease)
        {
            if (pressRelease)

                Communication.SendText(BuildCommand(CmdKeyEmu, ParamDigit9));
        }

        // Mobile Control's numeric keypad messenger maps /numDash and /numEnter to the accessory buttons,
        // so expose Dash and Enter through them
        public bool HasKeypadAccessoryButton1
        {
            get { return true; }
        }

        public bool HasKeypadAccessoryButton2
        {
            get { return true; }
        }

        public void KeypadAccessoryButton1(bool pressRelease)
        {
            Dash(pressRelease);
        }

        public string KeypadAccessoryButton1Label
        {
            get { return "-"; }
        }

        public void KeypadAccessoryButton2(bool pressRelease)
        {
            KeypadEnter(pressRelease);
        }

        public string KeypadAccessoryButton2Label
        {
            get { return "Enter"; }
        }

        #endregion

        #region ITransport Members

        public void ChapMinus(bool pressRelease)
        {
            LogUnsupported("ChapMinus");
        }

        public void ChapPlus(bool pressRelease)
        {
            LogUnsupported("ChapPlus");
        }

        public void FFwd(bool pressRelease)
        {
            LogUnsupported("FFwd");
        }

        public void Pause(bool pressRelease)
        {
            LogUnsupported("Pause");
        }

        public void Play(bool pressRelease)
        {
            LogUnsupported("Play");
        }

        public void Record(bool pressRelease)
        {
            LogUnsupported("Record");
        }

        public void Rewind(bool pressRelease)
        {
            LogUnsupported("Rewind");
        }

        public void Stop(bool pressRelease)
        {
            LogUnsupported("Stop");
        }

        #endregion

        #region IBasicVolumeWithFeedbackAdvanced Members

        // Only used by the Mobile Control volume messenger; not exposed on the SIMPL join map
        public int RawVolumeLevel
        {
            get { return _rawVolumeLevel; }
        }

        public eVolumeLevelUnits Units
        {
            get { return eVolumeLevelUnits.Percent; }
        }

        public int MaxVolumeLevel
        {
            get { return 100; }
        }

        #endregion

        #region IBasicVolumeWithFeedback Members

        public void VolumeUp(bool pressRelease)
        {
            Communication.SendText(BuildCommand(pressRelease ? CmdVolUp : CmdVolStop));
        }

        public void VolumeDown(bool pressRelease)
        {
            Communication.SendText(BuildCommand(pressRelease ? CmdVolDn : CmdVolStop));
        }

        public void MuteToggle()
        {
            Communication.SendText(BuildCommand(CmdMuteToggle));
        }

        public void MuteOn()
        {
            Communication.SendText(BuildCommand(CmdMuteOn));
        }

        public void MuteOff()
        {
            Communication.SendText(BuildCommand(CmdMuteOff));
        }

        public void SetVolume(ushort level)
        {
            // Essentials levels are 0-65535, the tuner takes 0-100
            Communication.SendText(BuildCommand(CmdVolLevel, "=" + EssentialsToPercent(level)));
        }

        #endregion

        #region Poll
        public void Poll()
        {
            Communication.SendText(BuildCommand(CmdPoll));
            Communication.SendText(BuildCommand(CmdPollAv));
        }

        #endregion

        #region IUiDisplayInfo Members

        public uint DisplayUiType
        {
            get { return DisplayUiConstants.TypeDirecTv; }
        }

        #endregion

		#region ISetTopBoxControls Members


        public DevicePresetsModel TvPresets { get; private set; }

        /// <summary>Raised when presets are loaded or saved, i.e. when <see cref="HasPresets"/> may have changed</summary>
        public event EventHandler PresetsChanged;

        private void OnPresetsChanged()
        {
            var handler = PresetsChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        public void LoadPresets(string filePath)
        {
            if (TvPresets != null)
            {
                TvPresets.SetFileName(filePath);
            }
            else
            {
                TvPresets = new DevicePresetsModel(Key + "-presets", this, filePath);
                TvPresets.PresetsLoaded += (s, a) => OnPresetsChanged();
                TvPresets.PresetsSaved += presets => OnPresetsChanged();
                DeviceManager.AddDevice(TvPresets);
            }

            foreach (var item in TvPresets.PresetsList)
            {
                this.LogInformation("Preset Name = {presetName}", item.Name);
            }
        }

        #endregion

        #region IDeviceInfoProvider Members

        public DeviceInfo DeviceInfo { get; private set; }


        public event DeviceInfoChangeHandler DeviceInfoChanged;

        public void UpdateDeviceInfo()
        {
            // request network info (the response chain also requests model/firmware)
            Communication.SendText(BuildCommand(CmdPollIp));
            Communication.SendText(BuildCommand(CmdPollInfo));
        }

        #endregion

        #region IRoutingSource Members

        #region IRoutingOutputs Members
        public RoutingOutputPort AnyOut { get; private set; }
        public RoutingPortCollection<RoutingOutputPort> OutputPorts { get; private set; }

        #endregion
        #endregion
    }
}

