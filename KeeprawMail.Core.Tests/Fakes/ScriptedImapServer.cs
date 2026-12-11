using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Utils;

namespace KeeprawMail.Core.Tests.Fakes;

/// <summary>
/// 供 MailKit 真实客户端连接的本地 IMAP4rev1 服务器（明文，127.0.0.1，仅测试用）。
/// 支持：LOGIN、LIST、EXAMINE/SELECT（UIDVALIDITY / UIDNEXT / HIGHESTMODSEQ）、
/// UID SEARCH ALL | UID set、FETCH / UID FETCH（UID FLAGS INTERNALDATE ENVELOPE BODYSTRUCTURE RFC822.SIZE MODSEQ
/// BODY[.PEEK][section]，CHANGEDSINCE）、可选 CONDSTORE。
/// 记录每条命令以及按 MIME 部分发送的字节数，用于客观统计请求数量与是否下载了附件。
/// </summary>
public sealed partial class ScriptedImapServer : IAsyncDisposable
{
    public sealed class Message
    {
        public required uint Uid { get; init; }
        public required MimeMessage Mime { get; init; }
        public bool Seen { get; set; }
        public bool Flagged { get; set; }
        public bool Deleted { get; set; }
        public ulong ModSeq { get; set; }
        public DateTimeOffset InternalDate { get; set; }
        internal byte[] Raw = Array.Empty<byte>();
        internal MimeMessage Parsed = null!;
    }

    public sealed class Mailbox
    {
        public required string Name { get; init; }
        public uint UidValidity { get; set; } = 1;
        public uint UidNext { get; set; } = 1;
        public ulong HighestModSeq { get; set; } = 1;
        /// <summary>SPECIAL-USE 属性名（不含反斜杠），例如 Trash / Archive。</summary>
        public string? SpecialUse { get; set; }
        /// <summary>只是一层目录，不能打开（LIST 返回 \Noselect）。</summary>
        public bool NoSelect { get; set; }
        public List<Message> Messages { get; } = new();
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
    private int _mailboxVersion;

    public Dictionary<string, Mailbox> Mailboxes { get; } = new(StringComparer.Ordinal);
    public bool CondStore { get; set; }
    public bool Idle { get; set; } = true;
    /// <summary>OAuth 验证：参数为用户名和 access token；返回 false 时服务器拒绝 XOAUTH2。未设置时接受。</summary>
    public Func<string, string?, bool>? OAuthValidator { get; set; }
    /// <summary>LOGIN 验证：参数为用户名和密码；返回 false 时服务器拒绝登录。未设置时接受。</summary>
    public Func<string, string, bool>? LoginValidator { get; set; }
    /// <summary>XOAUTH2 尝试（用户名，Token；Token 只用于测试断言，不写入日志）。</summary>
    public ConcurrentQueue<(string User, string? Token)> OAuthAttempts { get; } = new();
    public int Port { get; }

    /// <summary>每条命令（不含 tag），如 "UID FETCH 1:500 (UID FLAGS ...)"。</summary>
    public ConcurrentQueue<string> Commands { get; } = new();
    /// <summary>
    /// 发送给客户端的 BODY[section] 内容字节数（按 section 记录）。部分下载（BODY[section]&lt;offset.count&gt;）记录请求的 offset / count，
    /// 完整下载时两者为 null。由此可以从服务器一侧证明：是否请求过完整正文 / 附件，每封邮件实际发送了多少内容字节。
    /// </summary>
    public ConcurrentQueue<(uint Uid, string Section, int Bytes, int? Offset, int? Count)> SectionsSent { get; } = new();

    /// <summary>故障注入：对指定 UID 的部分下载返回 "NO"（单封失败）或 "DROP"（断开连接）；返回 null 时正常。</summary>
    public Func<uint, string?>? PartialFetchFault { get; set; }

    /// <summary>故障注入：对指定 UID 的整封 BODY.PEEK[] 下载返回 "NO" 或 "DROP"；返回 null 时正常。</summary>
    public Func<uint, string?>? RawFetchFault { get; set; }

    /// <summary>
    /// 故障注入：UID FETCH … BODYSTRUCTURE 的 UID 集合中只要有一个 UID 使其返回 true，整条命令就回答
    /// "NO Some messages could not be FETCHed (Failure)"（Gmail 在集合中某一封无法取出时的真实行为），不返回任何数据。
    /// </summary>
    public Func<uint, bool>? StructureFetchFault { get; set; }

    /// <summary>邮件写操作故障注入：参数为去掉 tag 的命令；返回 "NO" 时服务器拒绝且不执行，返回 "DROP" 时执行前断开连接。</summary>
    public Func<string, string?>? OperationFault { get; set; }
    public long BytesSent;

    public ScriptedImapServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptLoop);
    }

    public void ResetCounters()
    {
        Commands.Clear();
        SectionsSent.Clear();
        Interlocked.Exchange(ref BytesSent, 0);
    }

    /// <summary>非 LOGIN / LOGOUT / CAPABILITY / LIST / NOOP 的协议请求数。</summary>
    public int MailCommandCount => Commands.Count(c => !Regex.IsMatch(c, @"^(LOGIN|LOGOUT|CAPABILITY|LIST|NOOP|ENABLE|NAMESPACE|ID)\b", RegexOptions.IgnoreCase));

    public Mailbox AddMailbox(string name, uint uidValidity = 1)
    {
        lock (_gate)
        {
            var mb = new Mailbox { Name = name, UidValidity = uidValidity };
            Mailboxes[name] = mb;
            return mb;
        }
    }

    public Message Append(string mailbox, MimeMessage mime, bool seen = false, bool flagged = false)
    {
        var ms = new MemoryStream();
        mime.WriteTo(FormatOptions.Default.Clone().WithDos(), ms);
        return AppendRaw(mailbox, ms.ToArray(), seen, flagged);
    }

    /// <summary>IMAP APPEND 收到的原始字节落进文件夹；客户端随后看到的就是这同一份字节。</summary>
    public Message AppendRaw(string mailbox, byte[] raw, bool seen = false, bool flagged = false)
    {
        lock (_gate)
        {
            var mb = Mailboxes[mailbox];
            var parsed = MimeMessage.Load(new MemoryStream(raw));
            var m = new Message
            {
                Uid = mb.UidNext++, Mime = parsed, Seen = seen, Flagged = flagged, ModSeq = ++mb.HighestModSeq,
                InternalDate = parsed.Date == DateTimeOffset.MinValue ? DateTimeOffset.UnixEpoch : parsed.Date,
                Raw = raw, Parsed = parsed,
            };
            mb.Messages.Add(m);
            _mailboxVersion++;
            return m;
        }
    }

    public void SetFlags(string mailbox, uint uid, bool? seen = null, bool? flagged = null)
    {
        lock (_gate)
        {
            var mb = Mailboxes[mailbox];
            var m = mb.Messages.Single(x => x.Uid == uid);
            if (seen.HasValue) m.Seen = seen.Value;
            if (flagged.HasValue) m.Flagged = flagged.Value;
            m.ModSeq = ++mb.HighestModSeq;
        }
    }

    public void Expunge(string mailbox, uint uid)
    {
        lock (_gate)
        {
            var mb = Mailboxes[mailbox];
            mb.Messages.RemoveAll(x => x.Uid == uid);
            mb.HighestModSeq++;
        }
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private string Capabilities => "IMAP4rev1 LITERAL+ UIDPLUS MOVE NAMESPACE SPECIAL-USE" + (CondStore ? " CONDSTORE" : "") + (Idle ? " IDLE" : "");

    public void DropConnections()
    {
        foreach (var client in _clients.Values) client.Dispose();
    }

    private async Task HandleAsync(TcpClient client)
    {
        var clientId = client.GetHashCode();
        _clients[clientId] = client;
        using (client)
        {
            var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.Latin1);
            Mailbox? selected = null;
            try
            {
                await WriteAsync(stream, $"* OK [CAPABILITY {Capabilities}] scripted imap ready\r\n");
                string? line;
                while ((line = await reader.ReadLineAsync(_cts.Token)) != null)
                {
                    var sp = line.IndexOf(' ');
                    if (sp < 0) continue;
                    var tag = line[..sp];
                    var rest = line[(sp + 1)..];
                    Commands.Enqueue(rest);
                    var upper = rest.ToUpperInvariant();

                    if (upper.StartsWith("CAPABILITY"))
                        await WriteAsync(stream, $"* CAPABILITY {Capabilities}\r\n{tag} OK done\r\n");
                    else if (upper.StartsWith("LOGIN"))
                    {
                        var user = ParseMailboxArg(rest[6..]);
                        var pass = ParseMailboxArg(rest[(rest.LastIndexOf(' ') + 1)..]);
                        if (LoginValidator == null || LoginValidator(user, pass))
                            await WriteAsync(stream, $"{tag} OK [CAPABILITY {Capabilities}] logged in\r\n");
                        else
                            await WriteAsync(stream, $"{tag} NO [AUTHENTICATIONFAILED] Invalid credentials (Failure)\r\n");
                    }
                    else if (upper.StartsWith("AUTHENTICATE XOAUTH2"))
                    {
                        var authParts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        string? encoded = authParts.Length >= 3 ? authParts[2] : null;
                        if (encoded == null)
                        {
                            await WriteAsync(stream, "+ \r\n");
                            encoded = await reader.ReadLineAsync(_cts.Token);
                        }
                        string user = "";
                        string? token = null;
                        try
                        {
                            var payload = Encoding.Latin1.GetString(Convert.FromBase64String(encoded ?? ""));
                            var userMatch = Regex.Match(payload, "user=([^\x01]+)");
                            var tokenMatch = Regex.Match(payload, "auth=Bearer ([^\x01]+)");
                            if (userMatch.Success) user = userMatch.Groups[1].Value;
                            if (tokenMatch.Success) token = tokenMatch.Groups[1].Value;
                        }
                        catch (FormatException) { }
                        OAuthAttempts.Enqueue((user, token));
                        if (OAuthValidator?.Invoke(user, token) ?? true)
                            await WriteAsync(stream, $"{tag} OK [CAPABILITY {Capabilities}] authenticated\r\n");
                        else
                            await WriteAsync(stream, $"{tag} NO AUTHENTICATIONFAILED invalid token\r\n");
                    }
                    else if (upper.StartsWith("IDLE") && selected != null)
                    {
                        if (!Idle)
                            await WriteAsync(stream, $"{tag} BAD idle unsupported\r\n");
                        else
                            await HandleIdleAsync(stream, reader, selected, tag);
                    }
                    else if (upper.StartsWith("NOOP"))
                        await WriteAsync(stream, $"{tag} OK noop\r\n");
                    else if (upper.StartsWith("LOGOUT"))
                    {
                        await WriteAsync(stream, $"* BYE bye\r\n{tag} OK bye\r\n");
                        return;
                    }
                    else if (upper.StartsWith("NAMESPACE"))
                        await WriteAsync(stream, $"* NAMESPACE ((\"\" \"/\")) NIL NIL\r\n{tag} OK namespace done\r\n");
                    else if (upper.StartsWith("LIST"))
                        await WriteAsync(stream, HandleList(rest) + $"{tag} OK list done\r\n");
                    else if (upper.StartsWith("EXAMINE") || upper.StartsWith("SELECT"))
                    {
                        var readOnly = upper.StartsWith("EXAMINE");
                        var name = ParseMailboxArg(rest[(rest.IndexOf(' ') + 1)..]);
                        Mailbox? mb;
                        lock (_gate) Mailboxes.TryGetValue(name, out mb);
                        if (mb == null) { await WriteAsync(stream, $"{tag} NO [NONEXISTENT] no such mailbox\r\n"); continue; }
                        selected = mb;
                        string resp;
                        lock (_gate)
                        {
                            resp = "* FLAGS (\\Seen \\Flagged \\Deleted \\Draft \\Answered)\r\n" +
                                   $"* {mb.Messages.Count} EXISTS\r\n* 0 RECENT\r\n" +
                                   $"* OK [UIDVALIDITY {mb.UidValidity}] ok\r\n* OK [UIDNEXT {mb.UidNext}] ok\r\n" +
                                   (CondStore ? $"* OK [HIGHESTMODSEQ {mb.HighestModSeq}] ok\r\n" : "") +
                                   (readOnly ? "* OK [PERMANENTFLAGS ()] ok\r\n" : "* OK [PERMANENTFLAGS (\\Seen \\Flagged \\Deleted \\Draft \\Answered)] ok\r\n") +
                                   $"{tag} OK [{(readOnly ? "READ-ONLY" : "READ-WRITE")}] opened\r\n";
                        }
                        await WriteAsync(stream, resp);
                    }
                    else if (upper.StartsWith("APPEND "))
                    {
                        if (OperationFault?.Invoke(rest) is { } appendFault)
                        {
                            if (appendFault == "DROP") return;
                            await WriteAsync(stream, $"{tag} NO [SERVERBUG] injected operation failure\r\n");
                            continue;
                        }
                        var appendMatch = Regex.Match(rest, @"^APPEND\s+(?<mbox>""(?:[^""]|"""")*""|\S+)(?:\s+\((?<flags>[^)]*)\))?\s+\{(?<len>\d+)(?<plus>\+)?\}$", RegexOptions.IgnoreCase);
                        if (!appendMatch.Success)
                        {
                            await WriteAsync(stream, $"{tag} BAD unsupported append syntax\r\n");
                            continue;
                        }
                        if (!appendMatch.Groups["plus"].Success)
                            await WriteAsync(stream, "+ ready for literal\r\n");
                        var length = int.Parse(appendMatch.Groups["len"].Value, CultureInfo.InvariantCulture);
                        var chars = new char[length];
                        var offset = 0;
                        while (offset < length)
                        {
                            var read = await reader.ReadAsync(chars, offset, length - offset);
                            if (read == 0) throw new EndOfStreamException();
                            offset += read;
                        }
                        var raw = chars.Select(ch => (byte)ch).ToArray();
                        var ending = await reader.ReadLineAsync(_cts.Token);
                        if (ending != "") throw new InvalidDataException("APPEND literal must end with CRLF");
                        var mailboxName = ParseMailboxArg(appendMatch.Groups["mbox"].Value);
                        var flags = appendMatch.Groups["flags"].Value.ToUpperInvariant();
                        Message? appended = null;
                        Mailbox? appendMailbox = null;
                        lock (_gate)
                        {
                            if (Mailboxes.TryGetValue(mailboxName, out appendMailbox))
                                appended = AppendRaw(mailboxName, raw, flags.Contains("\\SEEN"), flags.Contains("\\FLAGGED"));
                        }
                        if (appended == null || appendMailbox == null)
                            await WriteAsync(stream, $"{tag} NO [NONEXISTENT] no such mailbox\r\n");
                        else
                            await WriteAsync(stream, $"{tag} OK [APPENDUID {appendMailbox.UidValidity} {appended.Uid}] append done\r\n");
                    }
                    else if (upper.StartsWith("UID STORE") && selected != null)
                    {
                        if (OperationFault?.Invoke(rest) is { } fault)
                        {
                            if (fault == "DROP") return;
                            await WriteAsync(stream, $"{tag} NO [SERVERBUG] injected operation failure\r\n");
                            continue;
                        }
                        await WriteAsync(stream, HandleStore(selected, rest["UID STORE ".Length..]) + $"{tag} OK store done\r\n");
                    }
                    else if ((upper.StartsWith("UID COPY") || upper.StartsWith("UID MOVE")) && selected != null)
                    {
                        if (OperationFault?.Invoke(rest) is { } fault)
                        {
                            if (fault == "DROP") return;
                            await WriteAsync(stream, $"{tag} NO [SERVERBUG] injected operation failure\r\n");
                            continue;
                        }
                        var move = upper.StartsWith("UID MOVE");
                        var response = HandleCopyOrMove(selected, rest[(move ? "UID MOVE ".Length : "UID COPY ".Length)..], move, out var copyUid);
                        await WriteAsync(stream, response + $"{tag} OK [COPYUID {copyUid}] {(move ? "move" : "copy")} done\r\n");
                    }
                    else if (upper.StartsWith("UID EXPUNGE") && selected != null)
                    {
                        if (OperationFault?.Invoke(rest) is { } fault)
                        {
                            if (fault == "DROP") return;
                            await WriteAsync(stream, $"{tag} NO [SERVERBUG] injected operation failure\r\n");
                            continue;
                        }
                        await WriteAsync(stream, HandleUidExpunge(selected, rest["UID EXPUNGE ".Length..]) + $"{tag} OK expunge done\r\n");
                    }
                    else if (upper.StartsWith("UID SEARCH") && selected != null)
                        await WriteAsync(stream, HandleSearch(selected, rest["UID SEARCH ".Length..]) + $"{tag} OK search done\r\n");
                    else if ((upper.StartsWith("UID FETCH") || upper.StartsWith("FETCH")) && selected != null)
                    {
                        var byUid = upper.StartsWith("UID ");
                        if (PartialFetchFault is { } fault && byUid)
                        {
                            var fm = Regex.Match(rest, @"^UID FETCH (\d+) \(BODY\.PEEK\[[^\]]*\]<\d+\.\d+>\)$", RegexOptions.IgnoreCase);
                            var action = fm.Success ? fault(uint.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture)) : null;
                            if (action == "NO") { await WriteAsync(stream, $"{tag} NO [SERVERBUG] injected failure\r\n"); continue; }
                            if (action == "DROP") return;
                        }
                        if (RawFetchFault is { } rawFault && byUid)
                        {
                            var rm = Regex.Match(rest, @"^UID FETCH (\d+) \(BODY(?:\.PEEK)?\[\]\)$", RegexOptions.IgnoreCase);
                            var rawAction = rm.Success ? rawFault(uint.Parse(rm.Groups[1].Value, CultureInfo.InvariantCulture)) : null;
                            if (rawAction == "NO") { await WriteAsync(stream, $"{tag} NO [SERVERBUG] injected raw failure\r\n"); continue; }
                            if (rawAction == "DROP") return;
                        }
                        if (StructureFetchFault is { } sf && byUid && upper.Contains("BODYSTRUCTURE"))
                        {
                            var setArg = rest["UID FETCH ".Length..].Split(' ')[0];
                            bool hit;
                            lock (_gate) hit = MatchUidSet(selected.Messages.Select(m => m.Uid).ToList(), setArg).Any(sf);
                            if (hit) { await WriteAsync(stream, $"{tag} NO Some messages could not be FETCHed (Failure)\r\n"); continue; }
                        }
                        var bytes = HandleFetch(selected, rest[(byUid ? "UID FETCH ".Length : "FETCH ".Length)..], byUid);
                        await WriteBytesAsync(stream, bytes);
                        await WriteAsync(stream, $"{tag} OK fetch done\r\n");
                    }
                    else
                        await WriteAsync(stream, $"{tag} BAD unsupported\r\n");
                }
            }
            catch { }
            _clients.TryRemove(clientId, out _);
        }
    }

    private async Task HandleIdleAsync(NetworkStream stream, StreamReader reader, Mailbox selected, string tag)
    {
        await WriteAsync(stream, "+ idling\r\n");
        int version;
        lock (_gate) version = _mailboxVersion;
        var readTask = reader.ReadLineAsync(_cts.Token).AsTask();
        while (true)
        {
            var changeTask = WaitForMailboxVersionChangeAsync(version);
            var completed = await Task.WhenAny(readTask, changeTask);
            if (completed == changeTask)
            {
                version = await changeTask;
                int count;
                lock (_gate) count = selected.Messages.Count;
                await WriteAsync(stream, $"* {count} EXISTS\r\n");
                continue;
            }

            var line = await readTask;
            if (line == null) return;
            if (line.Trim().Equals("DONE", StringComparison.OrdinalIgnoreCase))
            {
                await WriteAsync(stream, $"{tag} OK idle done\r\n");
                return;
            }
            await WriteAsync(stream, $"{tag} BAD expected DONE\r\n");
            return;
        }
    }

    private async Task<int> WaitForMailboxVersionChangeAsync(int version)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_mailboxVersion != version) return _mailboxVersion;
            }
            await Task.Delay(20, _cts.Token);
        }
    }

    private string HandleStore(Mailbox mb, string args)
    {
        // <set> +FLAGS[.SILENT] (\Seen \Flagged \Deleted) / -FLAGS...
        var m = Regex.Match(args, @"^(\S+)\s+([+-])FLAGS(\.SILENT)?\s+\(([^)]*)\)$", RegexOptions.IgnoreCase);
        if (!m.Success) throw new NotSupportedException(args);
        var add = m.Groups[2].Value == "+";
        var silent = m.Groups[3].Success;
        var flags = m.Groups[4].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => x.ToUpperInvariant()).ToList();
        var untagged = new StringBuilder();
        lock (_gate)
        {
            var all = mb.Messages.Select(x => x.Uid).ToList();
            foreach (var uid in MatchUidSet(all, m.Groups[1].Value))
            {
                var message = mb.Messages.Single(x => x.Uid == uid);
                foreach (var flag in flags)
                {
                    if (flag == "\\SEEN") message.Seen = add;
                    else if (flag == "\\FLAGGED") message.Flagged = add;
                    else if (flag == "\\DELETED") message.Deleted = add;
                }
                message.ModSeq = ++mb.HighestModSeq;
                if (!silent)
                {
                    var seq = mb.Messages.IndexOf(message) + 1;
                    var active = string.Join(" ", new[] { message.Seen ? "\\Seen" : null, message.Flagged ? "\\Flagged" : null, message.Deleted ? "\\Deleted" : null }.Where(x => x != null));
                    untagged.Append($"* {seq} FETCH (UID {uid} FLAGS ({active}))\r\n");
                }
            }
        }
        return untagged.ToString();
    }

    private string HandleCopyOrMove(Mailbox source, string args, bool move, out string copyUid)
    {
        var sp = args.IndexOf(' ');
        if (sp < 0) throw new NotSupportedException(args);
        var set = args[..sp];
        var destinationName = ParseMailboxArg(args[(sp + 1)..]);
        Mailbox? destination;
        lock (_gate) Mailboxes.TryGetValue(destinationName, out destination);
        if (destination == null) throw new InvalidOperationException("destination mailbox missing: " + destinationName);

        var sources = new List<uint>();
        var destinations = new List<uint>();
        var expunges = new StringBuilder();
        lock (_gate)
        {
            var uids = MatchUidSet(source.Messages.Select(x => x.Uid).ToList(), set);
            foreach (var uid in uids)
            {
                var message = source.Messages.Single(x => x.Uid == uid);
                var copy = new Message
                {
                    Uid = destination.UidNext++, Mime = message.Mime, Seen = message.Seen, Flagged = message.Flagged, Deleted = false,
                    ModSeq = ++destination.HighestModSeq, InternalDate = message.InternalDate, Raw = message.Raw, Parsed = message.Parsed,
                };
                destination.Messages.Add(copy);
                sources.Add(uid);
                destinations.Add(copy.Uid);
            }
            if (move)
            {
                // EXPUNGE 响应使用删除前的消息序号；按从后到前发送，避免客户端按旧序号误解后续行。
                var expunged = new List<(int Seq, uint Uid)>();
                foreach (var uid in uids)
                {
                    var index = source.Messages.FindIndex(x => x.Uid == uid);
                    if (index >= 0)
                    {
                        expunged.Add((index + 1, uid));
                        source.Messages.RemoveAt(index);
                        source.HighestModSeq++;
                    }
                }
                foreach (var item in expunged.OrderByDescending(x => x.Seq)) expunges.Append($"* {item.Seq} EXPUNGE\r\n");
            }
        }
        copyUid = destination.UidValidity + " " + CompressUidSet(sources) + " " + CompressUidSet(destinations);
        return expunges.ToString();
    }

    private string HandleUidExpunge(Mailbox mb, string set)
    {
        var expunged = new List<(int Seq, uint Uid)>();
        lock (_gate)
        {
            var uids = MatchUidSet(mb.Messages.Select(x => x.Uid).ToList(), set.Trim());
            foreach (var uid in uids)
            {
                var index = mb.Messages.FindIndex(x => x.Uid == uid && x.Deleted);
                if (index < 0) continue;
                expunged.Add((index + 1, uid));
                mb.Messages.RemoveAt(index);
                mb.HighestModSeq++;
            }
        }
        var sb = new StringBuilder();
        foreach (var item in expunged.OrderByDescending(x => x.Seq)) sb.Append($"* {item.Seq} EXPUNGE\r\n");
        return sb.ToString();
    }

    private static string CompressUidSet(IReadOnlyList<uint> uids)
    {
        if (uids.Count == 0) return "";
        var ordered = uids.OrderBy(u => u).ToList();
        var parts = new List<string>();
        var start = ordered[0];
        var previous = start;
        for (var i = 1; i <= ordered.Count; i++)
        {
            if (i < ordered.Count && ordered[i] == previous + 1)
            {
                previous = ordered[i];
                continue;
            }
            parts.Add(start == previous ? start.ToString(CultureInfo.InvariantCulture) : start + ":" + previous);
            if (i < ordered.Count) start = previous = ordered[i];
        }
        return string.Join(',', parts);
    }

    private string HandleList(string rest)
    {
        // LIST "reference" "pattern"：% 只匹配一层，* 匹配任意层（和真实服务器一样；MailKit 列文件夹时逐层发 %）。
        var args = Regex.Matches(rest, "\"((?:[^\"\\\\]|\\\\.)*)\"|(\\S+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToList();
        var pattern = args.Count >= 3 ? ImapUtf7.Decode(Unescape(args[1]) + Unescape(args[2])) : "*";
        var sb = new StringBuilder();
        if (pattern.Length == 0) return "* LIST (\\Noselect) \"/\" \"\"\r\n";
        var regex = new Regex("^" + string.Concat(pattern.Select(ch => ch == '*' ? ".*" : ch == '%' ? "[^/]*" : Regex.Escape(ch.ToString()))) + "$");
        lock (_gate)
        {
            // 只作为上级路径存在、自己不是邮箱的名字（如 "[Gmail]"、"其他文件夹"）也要列出来，带 \Noselect
            var names = new SortedSet<string>(Mailboxes.Keys, StringComparer.Ordinal);
            foreach (var key in Mailboxes.Keys)
                for (var i = key.IndexOf('/'); i > 0; i = key.IndexOf('/', i + 1))
                    names.Add(key[..i]);
            if (pattern.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) names.Add("INBOX");
            foreach (var name in names)
            {
                if (!regex.IsMatch(name)) continue;
                var attrs = new List<string>();
                if (!Mailboxes.TryGetValue(name, out var mb) || mb.NoSelect) attrs.Add("\\Noselect");
                if (mb?.SpecialUse is { Length: > 0 } special) attrs.Add("\\" + special);
                attrs.Add(names.Any(k => k.StartsWith(name + "/", StringComparison.Ordinal)) ? "\\HasChildren" : "\\HasNoChildren");
                sb.Append($"* LIST ({string.Join(' ', attrs)}) \"/\" {Quote(ImapUtf7.Encode(name))}\r\n");
            }
        }
        return sb.ToString();
    }

    private static string ParseMailboxArg(string s)
    {
        s = s.Trim();
        if (s.StartsWith('"'))
        {
            var end = 1;
            var sb = new StringBuilder();
            while (end < s.Length && s[end] != '"')
            {
                if (s[end] == '\\' && end + 1 < s.Length) end++;
                sb.Append(s[end]);
                end++;
            }
            return ImapUtf7.Decode(sb.ToString());
        }
        var sp = s.IndexOf(' ');
        return ImapUtf7.Decode(sp < 0 ? s : s[..sp]);
    }

    private static string Unescape(string s) => s.Replace("\\\"", "\"").Replace("\\\\", "\\");

    private string HandleSearch(Mailbox mb, string criteria)
    {
        List<uint> uids;
        lock (_gate)
        {
            var all = mb.Messages.Select(m => m.Uid).ToList();
            var c = criteria.Trim();
            if (c.StartsWith("RETURN", StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException(c);
            if (c.Equals("ALL", StringComparison.OrdinalIgnoreCase)) uids = all;
            else if (c.StartsWith("UID ", StringComparison.OrdinalIgnoreCase)) uids = MatchUidSet(all, c[4..].Trim());
            else throw new NotSupportedException(c);
        }
        return "* SEARCH" + string.Concat(uids.Select(u => " " + u)) + "\r\n";
    }

    /// <summary>RFC 3501 sequence-set 语义（UID）："*" 表示当前最大的 UID；n:* 在 n 大于最大 UID 时包含最大 UID。</summary>
    private static List<uint> MatchUidSet(List<uint> existing, string set)
    {
        var max = existing.Count == 0 ? 0u : existing.Max();
        var result = new SortedSet<uint>();
        foreach (var part in set.Split(','))
        {
            uint Parse(string x) => x == "*" ? max : uint.Parse(x, CultureInfo.InvariantCulture);
            var colon = part.IndexOf(':');
            uint lo, hi;
            if (colon < 0) lo = hi = Parse(part);
            else { lo = Parse(part[..colon]); hi = Parse(part[(colon + 1)..]); }
            if (lo > hi) (lo, hi) = (hi, lo);
            foreach (var u in existing) if (u >= lo && u <= hi) result.Add(u);
        }
        return result.ToList();
    }

    private byte[] HandleFetch(Mailbox mb, string args, bool byUid)
    {
        // <set> (<items>) [(CHANGEDSINCE n)]  |  <set> ITEM
        var sp = args.IndexOf(' ');
        var set = args[..sp];
        var rest = args[(sp + 1)..].Trim();
        string items;
        ulong? changedSince = null;
        if (rest.StartsWith('('))
        {
            var depth = 0; var end = 0;
            for (; end < rest.Length; end++)
            {
                if (rest[end] == '(') depth++;
                else if (rest[end] == ')' && --depth == 0) break;
            }
            items = rest[1..end];
            var mod = rest[(end + 1)..];
            var cs = Regex.Match(mod, @"CHANGEDSINCE (\d+)", RegexOptions.IgnoreCase);
            if (cs.Success) changedSince = ulong.Parse(cs.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        else items = rest;

        var output = new MemoryStream();
        lock (_gate)
        {
            List<(int Seq, Message M)> targets;
            var indexed = mb.Messages.Select((m, i) => (Seq: i + 1, M: m)).ToList();
            if (byUid)
            {
                var uids = new HashSet<uint>(MatchUidSet(mb.Messages.Select(m => m.Uid).ToList(), set));
                targets = indexed.Where(x => uids.Contains(x.M.Uid)).ToList();
            }
            else
            {
                var seqs = new HashSet<uint>(MatchUidSet(indexed.Select(x => (uint)x.Seq).ToList(), set));
                targets = indexed.Where(x => seqs.Contains((uint)x.Seq)).ToList();
            }
            if (changedSince.HasValue) targets = targets.Where(t => t.M.ModSeq > changedSince.Value).ToList();

            var tokens = TokenizeItems(items);
            foreach (var (seq, m) in targets)
            {
                var parts = new List<byte[]>();
                void Add(string s) => parts.Add(Encoding.ASCII.GetBytes(s));
                if (byUid || tokens.Any(t => t.Equals("UID", StringComparison.OrdinalIgnoreCase))) Add($"UID {m.Uid}");
                foreach (var tok in tokens)
                {
                    var t = tok.ToUpperInvariant();
                    switch (t)
                    {
                        case "UID": break;
                        case "FLAGS":
                            Add("FLAGS (" + string.Join(" ", new[] { m.Seen ? "\\Seen" : null, m.Flagged ? "\\Flagged" : null }.Where(x => x != null)) + ")");
                            break;
                        case "INTERNALDATE":
                            Add("INTERNALDATE \"" + m.InternalDate.ToString("dd-MMM-yyyy HH:mm:ss ", CultureInfo.InvariantCulture) + m.InternalDate.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", "") + "\"");
                            break;
                        case "RFC822.SIZE":
                            Add($"RFC822.SIZE {m.Raw.Length}");
                            break;
                        case "MODSEQ":
                            Add($"MODSEQ ({m.ModSeq})");
                            break;
                        case "ENVELOPE":
                            parts.Add(Concat(Encoding.ASCII.GetBytes("ENVELOPE "), Envelope(m.Parsed)));
                            break;
                        case "BODYSTRUCTURE":
                            parts.Add(Concat(Encoding.ASCII.GetBytes("BODYSTRUCTURE "), BodyStructure(m.Parsed.Body)));
                            break;
                        default:
                            var bm = Regex.Match(tok, @"^BODY(\.PEEK)?\[([^\]]*)\](<(\d+)\.(\d+)>)?$", RegexOptions.IgnoreCase);
                            if (bm.Success)
                            {
                                var section = bm.Groups[2].Value;
                                var data = Section(m, section);
                                var origin = "";
                                int? offset = null, count = null;
                                if (bm.Groups[3].Success)
                                {
                                    var start = int.Parse(bm.Groups[4].Value, CultureInfo.InvariantCulture);
                                    var len = int.Parse(bm.Groups[5].Value, CultureInfo.InvariantCulture);
                                    data = data.Skip(start).Take(len).ToArray();
                                    origin = $"<{start}>";
                                    offset = start;
                                    count = len;
                                }
                                SectionsSent.Enqueue((m.Uid, section, data.Length, offset, count));
                                parts.Add(Concat(Encoding.ASCII.GetBytes($"BODY[{section}]{origin} {{{data.Length}}}\r\n"), data));
                                if (bm.Groups[1].Success == false) m.Seen = true; // 非 PEEK 会设置 \Seen
                            }
                            else if (t is "RFC822" or "BODY")
                            {
                                throw new NotSupportedException(t);
                            }
                            break;
                    }
                }
                output.Write(Encoding.ASCII.GetBytes($"* {seq} FETCH ("));
                for (var i = 0; i < parts.Count; i++)
                {
                    if (i > 0) output.WriteByte((byte)' ');
                    output.Write(parts[i]);
                }
                output.Write(Encoding.ASCII.GetBytes(")\r\n"));
            }
        }
        return output.ToArray();
    }

    private static List<string> TokenizeItems(string items)
    {
        var list = new List<string>();
        var i = 0;
        while (i < items.Length)
        {
            if (items[i] == ' ') { i++; continue; }
            var start = i;
            var depth = 0;
            while (i < items.Length && (items[i] != ' ' || depth > 0))
            {
                if (items[i] is '[' or '(') depth++;
                else if (items[i] is ']' or ')') depth--;
                i++;
            }
            list.Add(items[start..i]);
        }
        return list;
    }

    // ---------------------------------------------------------------- MIME → IMAP

    private static readonly FormatOptions Dos = FormatOptions.Default.Clone().WithDos();

    private static byte[] Section(Message m, string section)
    {
        var msg = m.Parsed;
        var s = section.ToUpperInvariant();
        if (s.Length == 0) return m.Raw;
        if (s == "HEADER") return HeaderBytes(msg.Headers);
        if (s == "TEXT") return ContentBytes(msg.Body);

        var pieces = s.Split('.');
        MimeEntity entity = msg.Body;
        var idx = 0;
        for (; idx < pieces.Length && int.TryParse(pieces[idx], out var n); idx++)
        {
            if (entity is Multipart mp) entity = mp[n - 1];
            else if (n != 1) throw new InvalidOperationException("bad section " + section);
        }
        var suffix = idx < pieces.Length ? pieces[idx] : "";
        return suffix switch
        {
            "MIME" => HeaderBytes(entity.Headers),
            "" => ContentBytes(entity),
            _ => throw new NotSupportedException(section),
        };
    }

    private static byte[] HeaderBytes(HeaderList headers)
    {
        var ms = new MemoryStream();
        headers.WriteTo(Dos, ms);
        ms.Write("\r\n"u8);
        return ms.ToArray();
    }

    private static byte[] ContentBytes(MimeEntity entity)
    {
        var ms = new MemoryStream();
        entity.WriteTo(Dos, ms, contentOnly: true);
        return ms.ToArray();
    }

    private static byte[] Envelope(MimeMessage msg)
    {
        var parts = new List<byte[]>
        {
            NString(msg.Headers[HeaderId.Date] is { Length: > 0 } d ? d.Trim() : null),
            NString(RawHeader(msg, HeaderId.Subject)),
            Addresses(msg.From), Addresses(msg.Sender != null ? new InternetAddressList { msg.Sender } : msg.From),
            Addresses(msg.ReplyTo.Count > 0 ? msg.ReplyTo : msg.From), Addresses(msg.To), Addresses(msg.Cc), Addresses(msg.Bcc),
            NString(msg.InReplyTo == null ? null : "<" + msg.InReplyTo + ">"),
            NString(msg.MessageId == null ? null : "<" + msg.MessageId + ">"),
        };
        return Concat(Encoding.ASCII.GetBytes("("), Join(parts), Encoding.ASCII.GetBytes(")"));
    }

    private static string? RawHeader(MimeMessage msg, HeaderId id)
    {
        var h = msg.Headers.FirstOrDefault(x => x.Id == id);
        if (h == null) return null;
        return Encoding.Latin1.GetString(h.RawValue).Replace("\r\n", "").Replace("\n", "").Trim();
    }

    private static byte[] Addresses(InternetAddressList list)
    {
        var boxes = list.Mailboxes.ToList();
        if (boxes.Count == 0) return Encoding.ASCII.GetBytes("NIL");
        var items = boxes.Select(b =>
        {
            var at = b.Address.LastIndexOf('@');
            var name = string.IsNullOrEmpty(b.Name) ? null : Encoding.ASCII.GetString(Rfc2047.EncodePhrase(Encoding.UTF8, b.Name));
            return Concat(Encoding.ASCII.GetBytes("("), Join(new[] { NString(name), Encoding.ASCII.GetBytes("NIL"), NString(b.Address[..at]), NString(b.Address[(at + 1)..]) }), Encoding.ASCII.GetBytes(")"));
        }).ToList();
        return Concat(Encoding.ASCII.GetBytes("("), Concat(items.ToArray()), Encoding.ASCII.GetBytes(")"));
    }

    private static byte[] BodyStructure(MimeEntity entity)
    {
        switch (entity)
        {
            case Multipart mp:
            {
                var children = mp.Select(BodyStructure).ToArray();
                var param = Params(mp.ContentType.Parameters);
                return Concat(Encoding.ASCII.GetBytes("("), Concat(children), Encoding.ASCII.GetBytes(" "),
                    Join(new[] { NString(mp.ContentType.MediaSubtype), param, Encoding.ASCII.GetBytes("NIL NIL NIL") }), Encoding.ASCII.GetBytes(")"));
            }
            case MimePart part:
            {
                var content = ContentBytes(part);
                var ct = part.ContentType;
                // 与真实服务器一样报告邮件头中声明的传输编码原文（包括 "8-bit"、"x-uuencode" 等非标准值）；没有声明时按 MimeKit 的编码
                var declaredCte = part.Headers[HeaderId.ContentTransferEncoding];
                var cte = !string.IsNullOrWhiteSpace(declaredCte) ? declaredCte.Trim().ToUpperInvariant() : part.ContentTransferEncoding switch
                {
                    ContentEncoding.Base64 => "BASE64",
                    ContentEncoding.QuotedPrintable => "QUOTED-PRINTABLE",
                    ContentEncoding.EightBit => "8BIT",
                    ContentEncoding.Binary => "BINARY",
                    _ => "7BIT",
                };
                var fields = new List<byte[]>
                {
                    NString(ct.MediaType), NString(ct.MediaSubtype), Params(ct.Parameters),
                    NString(part.ContentId == null ? null : "<" + part.ContentId + ">"), Encoding.ASCII.GetBytes("NIL"),
                    NString(cte), Encoding.ASCII.GetBytes(content.Length.ToString(CultureInfo.InvariantCulture)),
                };
                if (ct.MediaType.Equals("text", StringComparison.OrdinalIgnoreCase))
                    fields.Add(Encoding.ASCII.GetBytes(CountLines(content).ToString(CultureInfo.InvariantCulture)));
                fields.Add(Encoding.ASCII.GetBytes("NIL")); // md5
                fields.Add(part.ContentDisposition == null
                    ? Encoding.ASCII.GetBytes("NIL")
                    : Concat(Encoding.ASCII.GetBytes("("), Join(new[] { NString(part.ContentDisposition.Disposition), Params(part.ContentDisposition.Parameters) }), Encoding.ASCII.GetBytes(")")));
                fields.Add(Encoding.ASCII.GetBytes("NIL NIL"));
                return Concat(Encoding.ASCII.GetBytes("("), Join(fields), Encoding.ASCII.GetBytes(")"));
            }
            case MessagePart mp:
            {
                // body-type-msg：MESSAGE RFC822 参数 id desc enc octets envelope body lines，随后扩展字段 md5 dsp lang loc
                var content = ContentBytes(mp);
                var fields = new List<byte[]>
                {
                    NString(mp.ContentType.MediaType), NString(mp.ContentType.MediaSubtype), Params(mp.ContentType.Parameters),
                    Encoding.ASCII.GetBytes("NIL NIL"), NString("7BIT"), Encoding.ASCII.GetBytes(content.Length.ToString(CultureInfo.InvariantCulture)),
                    Envelope(mp.Message!), BodyStructure(mp.Message!.Body!), Encoding.ASCII.GetBytes(CountLines(content).ToString(CultureInfo.InvariantCulture)),
                    Encoding.ASCII.GetBytes("NIL"),
                    mp.ContentDisposition == null
                        ? Encoding.ASCII.GetBytes("NIL")
                        : Concat(Encoding.ASCII.GetBytes("("), Join(new[] { NString(mp.ContentDisposition.Disposition), Params(mp.ContentDisposition.Parameters) }), Encoding.ASCII.GetBytes(")")),
                    Encoding.ASCII.GetBytes("NIL NIL"),
                };
                return Concat(Encoding.ASCII.GetBytes("("), Join(fields), Encoding.ASCII.GetBytes(")"));
            }
            default:
                throw new NotSupportedException(entity.GetType().Name);
        }
    }

    /// <summary>某封邮件发送的全部 BODY[...] 内容字节数。</summary>
    public long SectionBytesFor(uint uid) => SectionsSent.Where(x => x.Uid == uid).Sum(x => (long)x.Bytes);

    private static int CountLines(byte[] b) => b.Count(x => x == (byte)'\n');

    private static byte[] Params(ParameterList list)
    {
        if (list.Count == 0) return Encoding.ASCII.GetBytes("NIL");
        var items = list.SelectMany(p => new[] { NString(p.Name), NString(p.Value) }).ToList();
        return Concat(Encoding.ASCII.GetBytes("("), Join(items), Encoding.ASCII.GetBytes(")"));
    }

    private static byte[] NString(string? s)
    {
        if (s == null) return Encoding.ASCII.GetBytes("NIL");
        return Quote(s) is { } q ? Encoding.UTF8.GetBytes(q) : Encoding.ASCII.GetBytes("NIL");
    }

    private static string Quote(string s)
    {
        if (s.Any(c => c > 0x7E || c < 0x20))
        {
            var bytes = Encoding.UTF8.GetByteCount(s);
            return $"{{{bytes}}}\r\n{s}";
        }
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static byte[] Join(IEnumerable<byte[]> parts)
    {
        var ms = new MemoryStream();
        var first = true;
        foreach (var p in parts)
        {
            if (!first) ms.WriteByte((byte)' ');
            ms.Write(p);
            first = false;
        }
        return ms.ToArray();
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var ms = new MemoryStream();
        foreach (var p in parts) ms.Write(p);
        return ms.ToArray();
    }

    private async Task WriteAsync(NetworkStream s, string text) => await WriteBytesAsync(s, Encoding.UTF8.GetBytes(text));

    private async Task WriteBytesAsync(NetworkStream s, byte[] bytes)
    {
        Interlocked.Add(ref BytesSent, bytes.Length);
        await s.WriteAsync(bytes, _cts.Token);
        await s.FlushAsync(_cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _loop; } catch { }
    }
}

internal static class FormatOptionsExtensions
{
    public static FormatOptions WithDos(this FormatOptions o)
    {
        o.NewLineFormat = NewLineFormat.Dos;
        return o;
    }
}

/// <summary>IMAP 邮箱名的 modified UTF-7（RFC 3501 5.1.3）：真实服务器在 LIST / SELECT 里用它传非 ASCII 文件夹名。</summary>
internal static class ImapUtf7
{
    public static string Encode(string s)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length;)
        {
            if (s[i] is >= (char)0x20 and <= (char)0x7E)
            {
                sb.Append(s[i] == '&' ? "&-" : s[i].ToString());
                i++;
                continue;
            }
            var start = i;
            while (i < s.Length && s[i] is not (>= (char)0x20 and <= (char)0x7E)) i++;
            var b64 = Convert.ToBase64String(Encoding.BigEndianUnicode.GetBytes(s[start..i])).TrimEnd('=').Replace('/', ',');
            sb.Append('&').Append(b64).Append('-');
        }
        return sb.ToString();
    }

    public static string Decode(string s)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '&') { sb.Append(s[i]); continue; }
            var end = s.IndexOf('-', i);
            if (end == i + 1) { sb.Append('&'); i = end; continue; }
            var b64 = s[(i + 1)..end].Replace(',', '/');
            b64 += new string('=', (4 - b64.Length % 4) % 4);
            sb.Append(Encoding.BigEndianUnicode.GetString(Convert.FromBase64String(b64)));
            i = end;
        }
        return sb.ToString();
    }
}
