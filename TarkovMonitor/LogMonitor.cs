using System.Text;

namespace TarkovMonitor
{
    internal class LogMonitor
    {
        public string Path { get; set; }
        public GameLogType Type { get; set; }
        public event EventHandler InitialReadComplete;
        public event EventHandler<NewLogDataEventArgs> NewLogData;
        public event EventHandler<ExceptionEventArgs> Exception;
        private bool cancel;
        private const int MaxPendingBytes = 64 * 1024;
        private byte[] pending = [];
        private bool pendingInitial;
        private bool skipToNewline;

        public LogMonitor(string path, GameLogType logType)
        {
            Path = path;
            Type = logType;
            cancel = false;
        }

        public async Task Start()
        {
            await Task.Run(() =>
            {
                long fileBytesRead = 0;
                if (Type != GameLogType.Application)
                {
                    try
                    {
                        // if not reading from start, we read new log entries starting after the initial state of the log
                        fileBytesRead = new FileInfo(this.Path).Length;
                        InitialReadComplete?.Invoke(this, new());
                    }
                    catch (Exception ex)
                    {
                        Exception?.Invoke(this, new(ex, $"getting initial {this.Type} log data size"));
                        Thread.Sleep(5000);
                        Start();
                        return;
                    }
                }

                while (true)
                {
                    if (cancel) break;
                    try
                    {
                        var fileSize = new FileInfo(this.Path).Length;
                        if (fileSize > fileBytesRead)
                        {
                            //System.Diagnostics.Debug.WriteLine($"{this.Type} log has {fileSize - fileBytesRead} new bytes");
                            using var fs = new FileStream(this.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            fs.Seek(fileBytesRead, SeekOrigin.Begin);
                            ReadAvailable(fs, fileBytesRead == 0);
                            fileBytesRead = fs.Position;
                        }
                    }
                    catch (Exception ex) {
                        //System.Diagnostics.Debug.WriteLine($"Error reading {this.Type} log: {ex}");
                        Exception?.Invoke(this, new(ex, $"reading {this.Type} log data"));
                    }

                    Thread.Sleep(Type == GameLogType.Output ? 250 : 5000);
                }
            });
        }

        internal void ReadAvailable(Stream stream, bool initial)
        {
            // Keep incomplete application lines as bytes so a split UTF-8 character
            // survives the next poll. Output and notification logs are still immediate.
            var buffer = new byte[checked((int)(stream.Length - stream.Position) + pending.Length)];
            pending.CopyTo(buffer, 0);
            stream.ReadExactly(buffer.AsSpan(pending.Length));
            if (Type != GameLogType.Application)
            {
                Publish(buffer, initial);
                return;
            }

            ReadOnlySpan<byte> data = buffer;
            if (skipToNewline)
            {
                int end = data.IndexOf((byte)'\n');
                if (end < 0) return;
                data = data[(end + 1)..];
                skipToNewline = false;
            }

            bool completingProfile = pendingInitial && IsProfileSelection(pending);
            int completeLength = CompleteLength(data);
            var tail = data[completeLength..];
            skipToNewline = tail.Length > MaxPendingBytes;
            pending = skipToNewline ? [] : tail.ToArray();
            bool finishInitial = pendingInitial;
            pendingInitial = pending.Length > 0 && (initial || (finishInitial && completeLength == 0));

            data = data[..completeLength];
            if (finishInitial && !data.IsEmpty)
            {
                // Finish the historical record before delivering any live events.
                int firstLength = InitialRecordLength(data);
                Publish(data[..firstLength], true);
                data = data[firstLength..];
            }
            if (completingProfile && !pendingInitial) InitialReadComplete?.Invoke(this, EventArgs.Empty);
            if (!data.IsEmpty) Publish(data, initial);
            // Unrelated trailing fragments must not block initialization on idle log files.
            if (initial && !IsProfileSelection(pending)) InitialReadComplete?.Invoke(this, EventArgs.Empty);
        }

        private static bool IsProfileSelection(ReadOnlySpan<byte> data) =>
            data.IndexOf("|application|SelectedProfile "u8) >= 0 ||
            data.IndexOf("|application|SelectProfile "u8) >= 0 ||
            data.IndexOf("|application|PrepareSelectedProfileLocally "u8) >= 0;

        private static int InitialRecordLength(ReadOnlySpan<byte> data)
        {
            int end = data.IndexOf((byte)'\n');
            if (end < 0) return data.Length;
            if (data[..end].IndexOf("|application|Control settings:"u8) >= 0)
            {
                int close = data.IndexOf("\n}"u8);
                if (close >= 0)
                {
                    int newline = data[(close + 2)..].IndexOf((byte)'\n');
                    return newline < 0 ? data.Length : close + 2 + newline + 1;
                }
            }
            return end + 1;
        }

        private static int CompleteLength(ReadOnlySpan<byte> data)
        {
            // The settings header and its multiline JSON are one parser input.
            // Do not hold back later records if the JSON was never completed.
            int settings = data.LastIndexOf("|application|Control settings:"u8);
            if (settings >= 0)
            {
                var body = data[(settings + 1)..];
                if (body.IndexOf("\n}"u8) < 0 && body.IndexOf("|application|"u8) < 0)
                    return data[..settings].LastIndexOf((byte)'\n') + 1;
            }

            int start = data.LastIndexOf((byte)'\n') + 1;
            var tail = data[start..];
            if (tail.IsEmpty) return data.Length;

            // The original parser accepts complete events at EOF. Keep the closing
            // brace together with the Control settings header and JSON body.
            if (tail.TrimEnd((byte)'\r').SequenceEqual("}"u8)) return data.Length;
            int marker = tail.IndexOf("|application|"u8);
            if (marker < 0) return start;
            var message = tail[(marker + "|application|"u8.Length)..];
            if (IsProfileSelection(tail))
            {
                int account = message.IndexOf("AccountId:"u8);
                if (account < 0 || message.Length <= account + "AccountId:"u8.Length) return start;
            }
            ReadOnlySpan<byte> create = "TRACE-NetworkGameCreate"u8;
            if (create.StartsWith(message)) return start;
            if (message.StartsWith(create))
            {
                int id = message.IndexOf("shortId: "u8);
                if (id < 0 || message.Length - id < "shortId: "u8.Length + 6 || message[^1] == '\r')
                    return start;
            }
            return data.Length;
        }

        private void Publish(ReadOnlySpan<byte> data, bool initial) =>
            NewLogData?.Invoke(this, new NewLogDataEventArgs
            {
                Type = Type, Data = Encoding.UTF8.GetString(data), InitialRead = initial
            });

        public void Stop()
        {
            cancel = true;
        }
	}
	public class NewLogDataEventArgs : EventArgs
	{
		public GameLogType Type { get; set; }
		public string Data { get; set; }
        public bool InitialRead { get; set; }
	}
}
