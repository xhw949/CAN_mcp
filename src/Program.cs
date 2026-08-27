using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using Peak.Can.Basic;

namespace CanMcp
{
    internal static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetDllDirectory(string lpPathName);
    }

    internal sealed class CanOperationException : Exception
    {
        internal string Operation { get; private set; }
        internal TPCANStatus Status { get; private set; }
        internal ushort Channel { get; private set; }
        internal string Detail { get; private set; }

        internal CanOperationException(string operation, TPCANStatus status, ushort channel, string detail)
            : base(operation + " failed with " + status + (String.IsNullOrWhiteSpace(detail) ? String.Empty : " (" + detail + ")"))
        {
            Operation = operation;
            Status = status;
            Channel = channel;
            Detail = detail;
        }

        internal IDictionary<string, object> ToResult()
        {
            return new Dictionary<string, object>
            {
                { "error", true }, { "operation", Operation }, { "status", Status.ToString() },
                { "status_raw", ((uint)Status).ToString(CultureInfo.InvariantCulture) },
                { "channel", CanSession.ChannelName(Channel) }, { "detail", Detail }
            };
        }
    }

    internal sealed class CanSession : IDisposable
    {
        private const ushort LanguageEnglish = 0x09;
        private const int UsbChannelCount = 16;
        private readonly HashSet<ushort> openedChannels = new HashSet<ushort>();
        private string dllDirectory;

        internal CanSession()
        {
            dllDirectory = AppDomain.CurrentDomain.BaseDirectory;
            NativeMethods.SetDllDirectory(dllDirectory);
        }

        internal IDictionary<string, object> GetInfo()
        {
            return new Dictionary<string, object>
            {
                { "server_version", Program.ServerVersion },
                { "dll_directory", dllDirectory },
                { "dll_present", File.Exists(Path.Combine(dllDirectory, "PCANBasic.dll")) },
                { "opened_channels", OpenedChannelNames() },
                { "usb_channels", EnumerateUsbChannels() },
                { "default_channel", "first available PCAN_USBBUS channel" },
                { "default_baudrate", "500k" },
                { "default_listen_only", true },
                { "safety", "passive CAN monitor; listen-only is enabled by default and no transmit tool is exposed" }
            };
        }

        internal IDictionary<string, object> Open(string channelText, string baudText, bool listenOnly)
        {
            ushort channel = String.IsNullOrWhiteSpace(channelText) ? FindFirstAvailableChannel() : ParseChannel(channelText);
            TPCANBaudrate baud = ParseBaud(baudText);
            if (openedChannels.Contains(channel))
            {
                return new Dictionary<string, object>
                {
                    { "state", "already_open" }, { "channel", ChannelName(channel) },
                    { "baudrate", BaudName(baud) }, { "listen_only", ReadListenOnly(channel) }
                };
            }

            uint requestedListenOnly = listenOnly ? (uint)PCANBasic.PCAN_PARAMETER_ON : (uint)PCANBasic.PCAN_PARAMETER_OFF;
            TPCANStatus before = PCANBasic.SetValue(channel, TPCANParameter.PCAN_LISTEN_ONLY, ref requestedListenOnly, sizeof(UInt32));
            TPCANStatus status = PCANBasic.Initialize(channel, baud);
            ThrowOnStatus("CAN_Initialize", status, channel);
            openedChannels.Add(channel);

            bool configured = before == TPCANStatus.PCAN_ERROR_OK && ReadListenOnly(channel) == listenOnly;
            if (!configured)
            {
                status = PCANBasic.SetValue(channel, TPCANParameter.PCAN_LISTEN_ONLY, ref requestedListenOnly, sizeof(UInt32));
                if (status != TPCANStatus.PCAN_ERROR_OK)
                {
                    PCANBasic.Uninitialize(channel);
                    openedChannels.Remove(channel);
                    ThrowOnStatus("CAN_SetValue(PCAN_LISTEN_ONLY)", status, channel);
                }
            }

            bool actualListenOnly = ReadListenOnly(channel);
            if (actualListenOnly != listenOnly)
            {
                PCANBasic.Uninitialize(channel);
                openedChannels.Remove(channel);
                throw new InvalidOperationException("PCAN listen-only state did not match the requested value");
            }

            return new Dictionary<string, object>
            {
                { "state", "opened" }, { "channel", ChannelName(channel) },
                { "channel_raw", "0x" + channel.ToString("X", CultureInfo.InvariantCulture) },
                { "baudrate", BaudName(baud) }, { "listen_only", actualListenOnly },
                { "safety", actualListenOnly ? "passive listen-only monitoring; the PCAN controller does not acknowledge or transmit frames" : "listen-only disabled by explicit request; no application transmit tool is exposed" },
                { "next_step", "Call can_read or can_monitor to capture frames." }
            };
        }

        internal IDictionary<string, object> Close(string channelText)
        {
            ushort channel = ResolveOpenedChannel(channelText);
            TPCANStatus status = PCANBasic.Uninitialize(channel);
            ThrowOnStatus("CAN_Uninitialize", status, channel);

            openedChannels.Remove(channel);
            return new Dictionary<string, object>
            {
                { "state", "closed" },
                { "channel", ChannelName(channel) }
            };
        }

        internal IDictionary<string, object> SetFilter(string channelText, object fromId, object toId, string modeText)
        {
            ushort channel = ResolveOpenedChannel(channelText);
            uint from = ParseId(fromId);
            uint to = ParseId(toId);
            TPCANMode mode = ParseMode(modeText);

            TPCANStatus status = PCANBasic.FilterMessages(channel, from, to, mode);
            ThrowOnStatus("CAN_FilterMessages", status, channel);

            return new Dictionary<string, object>
            {
                { "state", "filter_set" },
                { "channel", ChannelName(channel) },
                { "from_id", "0x" + from.ToString("X", CultureInfo.InvariantCulture) },
                { "to_id", "0x" + to.ToString("X", CultureInfo.InvariantCulture) },
                { "mode", mode.ToString() }
            };
        }

        internal IDictionary<string, object> ClearFilter(string channelText)
        {
            ushort channel = ResolveOpenedChannel(channelText);
            uint filterMode = PCANBasic.PCAN_FILTER_OPEN;
            TPCANStatus status = PCANBasic.SetValue(channel, TPCANParameter.PCAN_MESSAGE_FILTER, ref filterMode, sizeof(UInt32));
            ThrowOnStatus("CAN_SetValue(PCAN_MESSAGE_FILTER)", status, channel);
            return new Dictionary<string, object>
            {
                { "state", "filter_cleared" }, { "channel", ChannelName(channel) }, { "filter", "open" }
            };
        }

        internal IDictionary<string, object> ReadFrame(string channelText)
        {
            ushort channel = ResolveOpenedChannel(channelText);
            TPCANMsg msg;
            TPCANTimestamp ts;
            TPCANStatus status = PCANBasic.Read(channel, out msg, out ts);

            if (status == TPCANStatus.PCAN_ERROR_QRCVEMPTY)
            {
                return new Dictionary<string, object>
                {
                    { "channel", ChannelName(channel) },
                    { "empty", true },
                    { "status", status.ToString() }
                };
            }
            ThrowOnStatus("CAN_Read", status, channel);

            return FrameResult(channel, msg, ts);
        }

        internal IDictionary<string, object> Monitor(string channelText, int durationMs, int maxFrames, bool includeFrames)
        {
            ushort channel = ResolveOpenedChannel(channelText);
            if (durationMs < 20 || durationMs > 10000) { throw new ArgumentException("duration_ms must be between 20 and 10000"); }
            if (maxFrames < 0 || maxFrames > 1000) { throw new ArgumentException("max_frames must be between 0 and 1000"); }

            List<object> frames = new List<object>();
            Dictionary<string, int> errors = new Dictionary<string, int>();
            Dictionary<string, FrameAggregate> aggregates = new Dictionary<string, FrameAggregate>();
            int totalFrames = 0;
            Stopwatch watch = Stopwatch.StartNew();

            while (watch.ElapsedMilliseconds < durationMs)
            {
                TPCANMsg msg;
                TPCANTimestamp ts;
                TPCANStatus status = PCANBasic.Read(channel, out msg, out ts);
                if (status == TPCANStatus.PCAN_ERROR_OK)
                {
                    totalFrames++;
                    IDictionary<string, object> frame = FrameResult(channel, msg, ts);
                    if (includeFrames && frames.Count < maxFrames) { frames.Add(frame); }
                    string key = Convert.ToString(frame["id"], CultureInfo.InvariantCulture);
                    FrameAggregate aggregate;
                    if (!aggregates.TryGetValue(key, out aggregate))
                    {
                        aggregate = new FrameAggregate(key, (bool)frame["extended"]);
                        aggregates.Add(key, aggregate);
                    }
                    aggregate.Add((ulong)frame["time_us"], (byte)frame["dlc"], Convert.ToString(frame["data_hex"], CultureInfo.InvariantCulture));
                }
                else if (status == TPCANStatus.PCAN_ERROR_QRCVEMPTY)
                {
                    System.Threading.Thread.Sleep(1);
                }
                else
                {
                    string key = status.ToString();
                    if (errors.ContainsKey(key)) { errors[key]++; } else { errors.Add(key, 1); }
                    System.Threading.Thread.Sleep(1);
                }
            }

            List<object> summaries = new List<object>();
            foreach (FrameAggregate aggregate in aggregates.Values) { summaries.Add(aggregate.ToResult()); }
            summaries.Sort(delegate(object left, object right)
            {
                int l = Convert.ToInt32(((IDictionary<string, object>)left)["count"], CultureInfo.InvariantCulture);
                int r = Convert.ToInt32(((IDictionary<string, object>)right)["count"], CultureInfo.InvariantCulture);
                return r.CompareTo(l);
            });

            return new Dictionary<string, object>
            {
                { "channel", ChannelName(channel) }, { "duration_ms", durationMs },
                { "frame_count", totalFrames }, { "returned_frame_count", frames.Count },
                { "dropped_frames", includeFrames ? Math.Max(0, totalFrames - frames.Count) : totalFrames },
                { "include_frames", includeFrames }, { "id_summary", summaries },
                { "frames", frames }, { "errors", errors }
            };
        }
        private sealed class FrameAggregate
        {
            private readonly string id;
            private readonly bool extended;
            private ulong firstUs;
            private ulong lastUs;
            private ulong previousUs;
            private ulong minIntervalUs = UInt64.MaxValue;
            private ulong maxIntervalUs;
            private ulong intervalSumUs;
            private int intervalCount;
            private int count;
            private byte lastDlc;
            private string lastDataHex;

            internal FrameAggregate(string id, bool extended) { this.id = id; this.extended = extended; }

            internal void Add(ulong timeUs, byte dlc, string dataHex)
            {
                if (count == 0) { firstUs = timeUs; }
                else
                {
                    ulong interval = timeUs >= previousUs ? timeUs - previousUs : 0;
                    minIntervalUs = Math.Min(minIntervalUs, interval);
                    maxIntervalUs = Math.Max(maxIntervalUs, interval);
                    intervalSumUs += interval;
                    intervalCount++;
                }
                count++;
                previousUs = timeUs;
                lastUs = timeUs;
                lastDlc = dlc;
                lastDataHex = dataHex;
            }

            internal IDictionary<string, object> ToResult()
            {
                return new Dictionary<string, object>
                {
                    { "id", id }, { "extended", extended }, { "count", count },
                    { "first_time_us", firstUs }, { "last_time_us", lastUs },
                    { "min_interval_us", intervalCount > 0 ? (object)minIntervalUs : null },
                    { "max_interval_us", intervalCount > 0 ? (object)maxIntervalUs : null },
                    { "average_interval_us", intervalCount > 0 ? (object)(intervalSumUs / (ulong)intervalCount) : null },
                    { "last_dlc", lastDlc }, { "last_data_hex", lastDataHex }
                };
            }
        }
        private IDictionary<string, object> FrameResult(ushort channel, TPCANMsg msg, TPCANTimestamp ts)
        {
            bool extended = ((int)msg.MSGTYPE & (int)TPCANMessageType.PCAN_MESSAGE_EXTENDED) != 0;
            bool rtr = ((int)msg.MSGTYPE & (int)TPCANMessageType.PCAN_MESSAGE_RTR) != 0;

            StringBuilder hex = new StringBuilder();
            List<int> bytes = new List<int>();
            int dataLength = Math.Min((int)msg.LEN, 8);
            for (int i = 0; i < dataLength; i++)
            {
                int b = msg.DATA[i];
                bytes.Add(b);
                if (i > 0) { hex.Append(' '); }
                hex.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }

            ulong micros = (ulong)ts.micros + 1000UL * (ulong)ts.millis + 0x100000000UL * 1000UL * (ulong)ts.millis_overflow;

            return new Dictionary<string, object>
            {
                { "channel", ChannelName(channel) },
                { "id", "0x" + msg.ID.ToString(extended ? "X8" : "X3", CultureInfo.InvariantCulture) },
                { "id_raw", msg.ID },
                { "extended", extended },
                { "rtr", rtr },
                { "dlc", msg.LEN },
                { "data_hex", hex.ToString() },
                { "data", bytes },
                { "time_us", micros },
                { "time_ms", ts.millis }
            };
        }

        private string ErrorText(TPCANStatus status)
        {
            try
            {
                StringBuilder sb = new StringBuilder(256);
                TPCANStatus s = PCANBasic.GetErrorText(status, LanguageEnglish, sb);
                if (s == TPCANStatus.PCAN_ERROR_OK) { return sb.ToString(); }
            }
            catch { }
            return null;
        }

        private string ChannelConditionText(ushort channel)
        {
            try
            {
                uint value;
                TPCANStatus status = PCANBasic.GetValue(channel, TPCANParameter.PCAN_CHANNEL_CONDITION, out value, sizeof(UInt32));
                if (status == TPCANStatus.PCAN_ERROR_OK)
                {
                    switch (value)
                    {
                        case PCANBasic.PCAN_CHANNEL_UNAVAILABLE: return "unavailable";
                        case PCANBasic.PCAN_CHANNEL_AVAILABLE: return "available";
                        case PCANBasic.PCAN_CHANNEL_OCCUPIED: return "occupied";
                        case PCANBasic.PCAN_CHANNEL_PCANVIEW: return "in_use_by_pcanview";
                        default: return "unknown(" + value + ")";
                    }
                }
                return "error(" + status + ": " + ErrorText(status) + ")";
            }
            catch (Exception ex) { return "exception(" + ex.Message + ")"; }
        }

        private IList<object> EnumerateUsbChannels()
        {
            List<object> channels = new List<object>();
            for (int i = 1; i <= UsbChannelCount; i++)
            {
                ushort channel = UsbChannelHandle(i);
                channels.Add(new Dictionary<string, object>
                {
                    { "channel", ChannelName(channel) },
                    { "channel_raw", "0x" + channel.ToString("X", CultureInfo.InvariantCulture) },
                    { "condition", ChannelConditionText(channel) },
                    { "opened_by_this_server", openedChannels.Contains(channel) }
                });
            }
            return channels;
        }

        private ushort FindFirstAvailableChannel()
        {
            for (int i = 1; i <= UsbChannelCount; i++)
            {
                ushort channel = UsbChannelHandle(i);
                if (ChannelConditionText(channel) == "available" || openedChannels.Contains(channel)) { return channel; }
            }
            throw new InvalidOperationException("no available PCAN-USB channel found; call can_info and close PcanView or other applications that occupy the channel");
        }

        private ushort ResolveOpenedChannel(string channelText)
        {
            ushort channel;
            if (String.IsNullOrWhiteSpace(channelText))
            {
                if (openedChannels.Count == 1) { foreach (ushort opened in openedChannels) { return opened; } }
                channel = FindFirstAvailableChannel();
            }
            else { channel = ParseChannel(channelText); }
            if (!openedChannels.Contains(channel)) { throw new InvalidOperationException(ChannelName(channel) + " is not open; call can_open first"); }
            return channel;
        }

        private bool ReadListenOnly(ushort channel)
        {
            uint value;
            TPCANStatus status = PCANBasic.GetValue(channel, TPCANParameter.PCAN_LISTEN_ONLY, out value, sizeof(UInt32));
            ThrowOnStatus("CAN_GetValue(PCAN_LISTEN_ONLY)", status, channel);
            return value == PCANBasic.PCAN_PARAMETER_ON;
        }

        private void ThrowOnStatus(string operation, TPCANStatus status, ushort channel)
        {
            if (status == TPCANStatus.PCAN_ERROR_OK) { return; }
            throw new CanOperationException(operation, status, channel, ErrorText(status));
        }

        private string OpenedChannelNames()
        {
            List<string> names = new List<string>();
            foreach (ushort ch in openedChannels) { names.Add(ChannelName(ch)); }
            return string.Join(",", names.ToArray());
        }

        internal static string ChannelName(ushort channel)
        {
            for (int i = 1; i <= UsbChannelCount; i++)
            {
                if (channel == UsbChannelHandle(i)) { return "PCAN_USBBUS" + i.ToString(CultureInfo.InvariantCulture); }
            }
            return "0x" + channel.ToString("X", CultureInfo.InvariantCulture);
        }

        private static ushort UsbChannelHandle(int number)
        {
            if (number < 1 || number > UsbChannelCount) { throw new ArgumentOutOfRangeException("number"); }
            return number <= 8 ? (ushort)(0x50 + number) : (ushort)(0x500 + number);
        }

        internal static ushort ParseChannel(object value)
        {
            if (value is int || value is long || value is uint || value is ushort)
            {
                int n = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                if (n < 0 || n > 0xFFFF) { throw new ArgumentException("channel out of range"); }
                return (ushort)n;
            }

            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (String.IsNullOrWhiteSpace(text)) { throw new ArgumentException("channel must not be empty when parsed explicitly"); }
            text = text.Trim();
            if (text.StartsWith("PCAN_USBBUS", StringComparison.OrdinalIgnoreCase))
            {
                int n;
                if (Int32.TryParse(text.Substring(11), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n >= 1 && n <= 16)
                {
                    return UsbChannelHandle(n);
                }
                throw new ArgumentException("unsupported PCAN_USBBUS number: " + text);
            }
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return (ushort)UInt32.Parse(text.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            }
            return (ushort)UInt32.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        internal static uint ParseId(object value)
        {
            if (value is int || value is long || value is uint || value is ushort)
            {
                return Convert.ToUInt32(value, CultureInfo.InvariantCulture);
            }
            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (String.IsNullOrWhiteSpace(text)) { throw new ArgumentException("id must not be empty"); }
            text = text.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || text.StartsWith("0X", StringComparison.OrdinalIgnoreCase))
            {
                return UInt32.Parse(text.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            }
            return UInt32.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        private static TPCANBaudrate ParseBaud(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) { return TPCANBaudrate.PCAN_BAUD_500K; }
            text = text.Trim().ToLowerInvariant();
            switch (text)
            {
                case "1m": case "1000000": case "1000": return TPCANBaudrate.PCAN_BAUD_1M;
                case "800k": case "800000": case "800": return TPCANBaudrate.PCAN_BAUD_800K;
                case "500k": case "500000": case "500": return TPCANBaudrate.PCAN_BAUD_500K;
                case "250k": case "250000": case "250": return TPCANBaudrate.PCAN_BAUD_250K;
                case "125k": case "125000": case "125": return TPCANBaudrate.PCAN_BAUD_125K;
                case "100k": case "100000": case "100": return TPCANBaudrate.PCAN_BAUD_100K;
                case "95k": return TPCANBaudrate.PCAN_BAUD_95K;
                case "83k": return TPCANBaudrate.PCAN_BAUD_83K;
                case "50k": case "50000": case "50": return TPCANBaudrate.PCAN_BAUD_50K;
                case "47k": return TPCANBaudrate.PCAN_BAUD_47K;
                case "33k": return TPCANBaudrate.PCAN_BAUD_33K;
                case "20k": case "20000": case "20": return TPCANBaudrate.PCAN_BAUD_20K;
                case "10k": case "10000": case "10": return TPCANBaudrate.PCAN_BAUD_10K;
                case "5k": case "5000": case "5": return TPCANBaudrate.PCAN_BAUD_5K;
                default:
                    if (text.StartsWith("0x"))
                    {
                        return (TPCANBaudrate)UInt16.Parse(text.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                    }
                    throw new ArgumentException("unsupported baudrate: " + text + " (use e.g. 500k / 250k / 1m)");
            }
        }

        private static string BaudName(TPCANBaudrate baud)
        {
            switch (baud)
            {
                case TPCANBaudrate.PCAN_BAUD_1M: return "1M";
                case TPCANBaudrate.PCAN_BAUD_800K: return "800k";
                case TPCANBaudrate.PCAN_BAUD_500K: return "500k";
                case TPCANBaudrate.PCAN_BAUD_250K: return "250k";
                case TPCANBaudrate.PCAN_BAUD_125K: return "125k";
                case TPCANBaudrate.PCAN_BAUD_100K: return "100k";
                case TPCANBaudrate.PCAN_BAUD_50K: return "50k";
                case TPCANBaudrate.PCAN_BAUD_20K: return "20k";
                case TPCANBaudrate.PCAN_BAUD_10K: return "10k";
                case TPCANBaudrate.PCAN_BAUD_5K: return "5k";
                default: return "0x" + ((ushort)baud).ToString("X", CultureInfo.InvariantCulture);
            }
        }

        private static TPCANMode ParseMode(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) { return TPCANMode.PCAN_MODE_STANDARD; }
            text = text.Trim().ToLowerInvariant();
            if (text == "extended" || text == "ext" || text == "29") { return TPCANMode.PCAN_MODE_EXTENDED; }
            if (text == "standard" || text == "std" || text == "11") { return TPCANMode.PCAN_MODE_STANDARD; }
            throw new ArgumentException("mode must be 'standard' or 'extended'");
        }

        public void Dispose()
        {
            foreach (ushort channel in new List<ushort>(openedChannels))
            {
                try { PCANBasic.Uninitialize(channel); }
                catch { }
            }
            openedChannels.Clear();
        }
    }

    internal static class Program
    {
        internal const string ServerVersion = "0.2.0";
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly CanSession Session = new CanSession();

        public static int Main(string[] args)
        {
            Console.InputEncoding = Encoding.UTF8;
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });

            try
            {
                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    if (String.IsNullOrWhiteSpace(line)) { continue; }
                    HandleMessage(line);
                }
                return 0;
            }
            finally
            {
                Session.Dispose();
            }
        }

        private static void HandleMessage(string line)
        {
            IDictionary<string, object> request;
            object id = null;
            try
            {
                request = Json.DeserializeObject(line) as IDictionary<string, object>;
                if (request == null) { throw new System.IO.InvalidDataException("request must be a JSON object"); }

                request.TryGetValue("id", out id);
                string method = GetString(request, "method");
                if (String.IsNullOrWhiteSpace(method)) { throw new System.IO.InvalidDataException("request method is missing"); }

                if (id == null) { return; }

                object result;
                switch (method)
                {
                    case "initialize": result = Initialize(request); break;
                    case "ping": result = new Dictionary<string, object>(); break;
                    case "tools/list": result = new Dictionary<string, object> { { "tools", BuildTools() } }; break;
                    case "tools/call": result = CallTool(request); break;
                    default: WriteError(id, -32601, "method not found: " + method); return;
                }

                WriteResult(id, result);
            }
            catch (Exception ex)
            {
                if (id != null) { WriteError(id, -32603, ex.Message); }
            }
        }

        private static object Initialize(IDictionary<string, object> request)
        {
            IDictionary<string, object> parameters = GetDictionary(request, "params");
            string protocolVersion = parameters == null ? null : GetString(parameters, "protocolVersion");
            if (String.IsNullOrWhiteSpace(protocolVersion)) { protocolVersion = "2025-06-18"; }

            return new Dictionary<string, object>
            {
                { "protocolVersion", protocolVersion },
                { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object>() } } },
                { "serverInfo", new Dictionary<string, object> { { "name", "can-mcp" }, { "version", ServerVersion } } },
                { "instructions", "Passive PCAN bus monitor through PCANBasic.dll. can_open automatically selects the first available PCAN-USB channel at 500k and enables listen-only by default. Use can_read / can_monitor to capture frames. No transmit tool is exposed." }
            };
        }

        private static IList<object> BuildTools()
        {
            List<object> tools = new List<object>();
            tools.Add(Tool(
                "can_info",
                "Inspect the PCAN runtime and enumerate PCAN_USBBUS1..16. Use this before opening a channel or when hardware is unavailable/occupied. It returns each channel condition, channels opened by this server, the bundled DLL path, and the passive-monitor safety policy.",
                Schema(new Dictionary<string, object>())));
            tools.Add(Tool(
                "can_open",
                "Open a PCAN channel for passive monitoring. When channel is omitted, the first available PCAN-USB channel is selected automatically; baudrate defaults to 500k and listen_only defaults to true. Listen-only prevents the PCAN controller from acknowledging or transmitting frames; no transmit tool is exposed.",
                Schema(new Dictionary<string, object>
                {
                    { "channel", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional PCAN_USBBUS1..16 or numeric handle. Omit to auto-select the first available USB channel." } } },
                    { "baudrate", new Dictionary<string, object> { { "type", "string" }, { "description", "CAN bitrate such as 500k, 250k, 125k, or 1m. Default 500k." } } },
                    { "listen_only", new Dictionary<string, object> { { "type", "boolean" }, { "default", true }, { "description", "Keep true for passive monitoring. False must be an explicit choice; the MCP still exposes no transmit tool." } } }
                })));
            tools.Add(Tool(
                "can_close",
                "Close a channel opened by this MCP server. Omit channel when exactly one channel is open. This releases the PCAN client handle and clears this server's local channel state.",
                Schema(new Dictionary<string, object>
                {
                    { "channel", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional opened channel. Omit when exactly one channel is open." } } }
                })));
            tools.Add(Tool(
                "can_read",
                "Read one frame from an already-open channel receive queue. Omit channel when exactly one is open. A quiet queue is returned as empty=true with PCAN_ERROR_QRCVEMPTY; other PCAN failures are MCP errors.",
                Schema(new Dictionary<string, object>
                {
                    { "channel", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional opened channel. Omit when exactly one channel is open." } } }
                })));
            tools.Add(Tool(
                "can_monitor",
                "Capture CAN frames for a bounded duration and always return a per-ID summary with counts, timing statistics, and the latest payload. Raw frames are optional and capped by max_frames so high-rate traffic does not flood the AI context; extra raw frames are counted in dropped_frames. The channel must already be open.",
                Schema(new Dictionary<string, object>
                {
                    { "channel", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional opened channel. Omit when exactly one channel is open." } } },
                    { "duration_ms", new Dictionary<string, object> { { "type", "integer" }, { "minimum", 20 }, { "maximum", 10000 }, { "default", 1000 }, { "description", "Capture duration in milliseconds (20..10000)." } } },
                    { "max_frames", new Dictionary<string, object> { { "type", "integer" }, { "minimum", 0 }, { "maximum", 1000 }, { "default", 200 }, { "description", "Maximum raw frames returned. All frames still contribute to id_summary." } } },
                    { "include_frames", new Dictionary<string, object> { { "type", "boolean" }, { "default", true }, { "description", "Set false for summary-only capture and minimal context usage." } } }
                })));
            tools.Add(Tool(
                "can_set_filter",
                "Add a receive-filter ID range to an already-open channel. PCAN filter calls are cumulative: each call expands the accepted ranges rather than replacing previous ones. Call can_clear_filter first when a clean filter state is required.",
                Schema(new Dictionary<string, object>
                {
                    { "channel", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional opened channel. Omit when exactly one channel is open." } } },
                    { "from_id", new Dictionary<string, object> { { "type", "string" }, { "description", "Lowest accepted CAN ID, for example 0x100." } } },
                    { "to_id", new Dictionary<string, object> { { "type", "string" }, { "description", "Highest accepted CAN ID, for example 0x1FF." } } },
                    { "mode", new Dictionary<string, object> { { "type", "string" }, { "enum", new object[] { "standard", "extended" } }, { "default", "standard" }, { "description", "11-bit standard or 29-bit extended IDs." } } }
                }, new object[] { "from_id", "to_id" })));
            tools.Add(Tool(
                "can_clear_filter",
                "Reset the receive filter on an already-open channel to fully open. Use this before applying a replacement filter because can_set_filter ranges accumulate.",
                Schema(new Dictionary<string, object>
                {
                    { "channel", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional opened channel. Omit when exactly one channel is open." } } }
                })));
            return tools;
        }
        private static object CallTool(IDictionary<string, object> request)
        {
            IDictionary<string, object> parameters = GetDictionary(request, "params");
            string name = parameters == null ? null : GetString(parameters, "name");
            IDictionary<string, object> arguments = parameters == null ? null : GetDictionary(parameters, "arguments");
            if (arguments == null) { arguments = new Dictionary<string, object>(); }

            try
            {
                object data;
                switch (name)
                {
                    case "can_info":
                        data = Session.GetInfo();
                        break;
                    case "can_open":
                        data = Session.Open(GetString(arguments, "channel"), GetString(arguments, "baudrate"), GetBool(arguments, "listen_only", true));
                        break;
                    case "can_close":
                        data = Session.Close(GetString(arguments, "channel"));
                        break;
                    case "can_read":
                        data = Session.ReadFrame(GetString(arguments, "channel"));
                        break;
                    case "can_monitor":
                        data = Session.Monitor(GetString(arguments, "channel"), GetInt(arguments, "duration_ms", 1000), GetInt(arguments, "max_frames", 200), GetBool(arguments, "include_frames", true));
                        break;
                    case "can_set_filter":
                        data = Session.SetFilter(
                            GetString(arguments, "channel"),
                            GetValue(arguments, "from_id"),
                            GetValue(arguments, "to_id"),
                            GetString(arguments, "mode"));
                        break;
                    case "can_clear_filter":
                        data = Session.ClearFilter(GetString(arguments, "channel"));
                        break;
                    default:
                        throw new ArgumentException("unknown tool: " + name);
                }
                return ToolResult(data, false);
            }
            catch (CanOperationException ex)
            {
                return ToolResult(ex.ToResult(), true);
            }
            catch (Exception ex)
            {
                return ToolResult(new Dictionary<string, object> { { "error", ex.Message } }, true);
            }
        }

        private static object Tool(string name, string description, object inputSchema)
        {
            bool changesState = name == "can_open" || name == "can_close" || name == "can_set_filter" || name == "can_clear_filter";
            return new Dictionary<string, object>
            {
                { "name", name },
                { "description", description },
                { "inputSchema", inputSchema },
                { "annotations", new Dictionary<string, object> { { "readOnlyHint", !changesState }, { "destructiveHint", false }, { "idempotentHint", !changesState }, { "openWorldHint", false } } }
            };
        }

        private static object Schema(IDictionary<string, object> properties)
        {
            return Schema(properties, new object[0]);
        }

        private static object Schema(IDictionary<string, object> properties, object[] required)
        {
            return new Dictionary<string, object>
            {
                { "type", "object" },
                { "properties", properties },
                { "required", required },
                { "additionalProperties", false }
            };
        }

        private static object ToolResult(object data, bool isError)
        {
            string text = Json.Serialize(data);
            return new Dictionary<string, object>
            {
                { "content", new object[] { new Dictionary<string, object> { { "type", "text" }, { "text", text } } } },
                { "structuredContent", data },
                { "isError", isError }
            };
        }

        private static void WriteResult(object id, object result)
        {
            WriteJson(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "result", result } });
        }

        private static void WriteError(object id, int code, string message)
        {
            WriteJson(new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id },
                { "error", new Dictionary<string, object> { { "code", code }, { "message", message } } }
            });
        }

        private static void WriteJson(object value)
        {
            Console.WriteLine(Json.Serialize(value));
        }

        private static IDictionary<string, object> GetDictionary(IDictionary<string, object> source, string key)
        {
            object value;
            if (source != null && source.TryGetValue(key, out value)) { return value as IDictionary<string, object>; }
            return null;
        }

        private static IList<object> GetList(IDictionary<string, object> source, string key)
        {
            object value;
            if (source != null && source.TryGetValue(key, out value))
            {
                object[] array = value as object[];
                if (array != null) { return array; }
                ArrayList list = value as ArrayList;
                if (list != null) { return list.ToArray(); }
            }
            return null;
        }

        private static string GetString(IDictionary<string, object> source, string key)
        {
            object value;
            return source != null && source.TryGetValue(key, out value) && value != null ? Convert.ToString(value) : null;
        }

        private static int GetInt(IDictionary<string, object> source, string key, int defaultValue)
        {
            object value;
            if (source != null && source.TryGetValue(key, out value) && value != null) { return Convert.ToInt32(value); }
            return defaultValue;
        }

        private static bool GetBool(IDictionary<string, object> source, string key, bool defaultValue)
        {
            object value;
            if (source != null && source.TryGetValue(key, out value) && value != null) { return Convert.ToBoolean(value); }
            return defaultValue;
        }

        private static object GetValue(IDictionary<string, object> source, string key)
        {
            object value;
            return source != null && source.TryGetValue(key, out value) ? value : null;
        }
    }
}
