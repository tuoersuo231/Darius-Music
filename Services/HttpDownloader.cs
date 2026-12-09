using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace CurrentLyrics.Services;

/// <summary>
/// 自适应分片下载器。
///
/// 背景（2026-12 实测，80 MB 安装包，走 https://darius.ethan231.top）：
///   · 单条 TCP 连接跨境只有 0.16–0.38 MB/s，客户端被丢包/拥塞窗口锁死；
///   · 边缘**已有**这份文件时，8 路并行能到 1.73–1.86 MB/s（约 7 倍）；
///   · 边缘**没有**（回源）时，家里上行只有 ~0.2 MB/s，8 路并行里有一半分片一个字节都拿不到，
///     聚合反而只有 0.29 MB/s —— 并行不是万能的。
///
/// 所以这里不假设并行一定划算：
///   1. 先探测是否支持 Range；
///   2. 开 N 组分片并发拉；
///   3. 同时挂一个看门狗，20 秒内整体没有新字节就判定“这条链路吃不下并行”，
///      立刻停掉并发，改成单连接按缺口依次续传（已经写进文件的字节不重下）。
///   4. 任一分片卡住 25 秒无数据会单独重连那一段。
///
/// 结果：能并行时享受 7 倍，不能并行时退化成“慢但一定下得完”，不会卡死在重试里。
/// </summary>
public static class HttpDownloader
{
    public const int DefaultParallel = 8;
    private const int MaxParallel = 16;
    private const long MinChunkBytes = 4L * 1024 * 1024;   // 比这更小的文件并行没意义
    private const int StallSeconds = 25;                    // 单个分片多久没数据就重连
    private const int WatchdogSeconds = 12;                 // 整体多久没进展就放弃并行
    private const int AttemptsPerChunk = 5;
    private const long ProbeBytes = 2 * 1024 * 1024;        // 探速最多读这么多
    private const int ProbeSeconds = 25;                    // 含 TTFB 的硬上限
    private const double ProbeStreamSeconds = 3;            // 只按真正在传的这段时间算速度
    private const double FastEnough = 1.5 * 1048576;        // 单流已经这么快就别并发了

    public sealed record Report(bool Ranged, int Parallel, long Bytes, double Seconds)
    {
        public double MegaBytesPerSecond => Seconds > 0 ? Bytes / Seconds / 1048576.0 : 0;

        public string Summary =>
            $"{(Ranged ? Parallel + " 路" : "单连接")} {MegaBytesPerSecond:F2} MB/s, " +
            $"{Seconds:F1}s, {Bytes / 1048576.0:F1} MB";
    }

    /// <summary>共享客户端。关闭自动解压（Range 必须按原始字节算），连接数放宽到并发上限。</summary>
    public static HttpClient CreateClient(TimeSpan? connectTimeout = null) =>
        new(new SocketsHttpHandler
        {
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(20),
            MaxConnectionsPerServer = MaxParallel + 8,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            // 大文件下载不能用整体超时，否则下了 5 分钟会被整段砍掉；卡死交给看门狗。
            Timeout = Timeout.InfiniteTimeSpan,
        };

    /// <summary>一个候选源和它实测的单流速度（字节/秒）。</summary>
    public sealed record Source(string Url, double BytesPerSecond);

    /// <summary>
    /// 在多个候选源里挑最快的，返回按速度从快到慢排好的列表。
    ///
    /// 为什么需要：主源是家里上行 + Cloudflare 隧道，回源只有 ~0.2 MB/s；同一个文件在
    /// 公共镜像上实测 11–16 MB/s。所以每次下载先各源探一下速（最多 2 MB / 5 秒），
    /// 从最快的开始试，失败/哈希不符再换下一个。
    /// </summary>
    public static async Task<List<Source>> PickFastestAsync(
        HttpClient http,
        IReadOnlyList<string> candidates,
        Action<string>? log,
        CancellationToken token)
    {
        var unique = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unique.Count == 0) return new List<Source>();
        if (unique.Count == 1 && log is null) return new List<Source> { new(unique[0], 0) };

        var probes = unique.Select(async url =>
        {
            long got = 0;
            var stream = Stopwatch.StartNew();
            var started = false;
            try
            {
                // 探速有两条坑，都踩过了：
                //  1) 不能用 Range —— 公共镜像对分片请求只能回源，实测同一文件分段 0.4–0.6 MB/s，
                //     普通 GET 却是 13 MB/s，用 Range 会把镜像误判成慢源。
                //  2) 不能把 TTFB 算进速度 —— hk.gh-proxy.com 光响应头就要 4.7 秒，5 秒预算里几乎
                //     没时间传数据。所以计时从**收到第一个字节**才开始。
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(TimeSpan.FromSeconds(ProbeSeconds));
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                if (!response.IsSuccessStatusCode) return new Source(url, 0);
                await using var input = await response.Content.ReadAsStreamAsync(budget.Token);
                var buffer = new byte[65536];
                while (got < ProbeBytes)
                {
                    var read = await input.ReadAsync(buffer, budget.Token);
                    if (read <= 0) break;
                    if (!started)
                    {
                        started = true;
                        stream.Restart();
                    }
                    got += read;
                    if (stream.Elapsed.TotalSeconds >= ProbeStreamSeconds) break;
                }
            }
            catch (Exception) when (!token.IsCancellationRequested) { }
            return new Source(url, started ? got / Math.Max(0.05, stream.Elapsed.TotalSeconds) : 0);
        }).ToList();

        var results = await Task.WhenAll(probes);
        var ordered = results.OrderByDescending(r => r.BytesPerSecond).ToList();
        if (log != null)
        {
            foreach (var source in ordered)
                log($"探测 {Host(source.Url)} : " +
                    (source.BytesPerSecond > 0 ? (source.BytesPerSecond / 1048576.0).ToString("F2") + " MB/s" : "不可用"));
        }
        return ordered;
    }

    private static string Host(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

    /// <summary>下载到本地文件。能并行就并行，不能就单连接续传。</summary>
    /// <param name="singleStreamSpeed">
    /// 这个源实测的单流速度（来自 <see cref="PickFastestAsync"/>）。单流已经很快（镜像/CDN）时
    /// 不再并发——实测对镜像开 8 路反而从 12 MB/s 掉到 2.8 MB/s。
    /// </param>
    public static async Task<Report> DownloadAsync(
        HttpClient http,
        string url,
        string target,
        IProgress<double>? progress = null,
        Action<string>? log = null,
        CancellationToken token = default,
        double singleStreamSpeed = 0)
    {
        var clock = Stopwatch.StartNew();
        var (ranged, total) = await ProbeAsync(http, url, token);

        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (!ranged || total <= 0 || (singleStreamSpeed >= FastEnough && total < 400L * 1024 * 1024))
        {
            var bytes = await SingleAsync(http, url, target, total, progress, token);
            return new Report(false, 1, bytes, clock.Elapsed.TotalSeconds);
        }

        // 先按完整长度占位，各分片直接 seek 到自己的偏移写，省掉一次 100 MB 的拼接。
        await using (var alloc = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1, true))
            alloc.SetLength(total);

        long downloaded = 0, lastReport = 0;
        void OnBytes(int n)
        {
            var sum = Interlocked.Add(ref downloaded, n);
            if (progress is null) return;
            var now = clock.ElapsedMilliseconds;
            var prev = Interlocked.Read(ref lastReport);
            // 限流到 ~6 次/秒：8 个分片同时进来也不该把 UI 刷爆。
            if (now - prev >= 160 && Interlocked.CompareExchange(ref lastReport, now, prev) == prev)
                progress.Report(Math.Min(1.0, (double)sum / total));
        }

        var parallel = (int)Math.Clamp(total / MinChunkBytes, 4, DefaultParallel);
        var segments = Split(total, parallel);
        var written = new long[segments.Count];

        using var parallelCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var stopWatchdog = new CancellationTokenSource();
        var stalled = 0;

        var tasks = segments.Select((seg, index) => PullSegmentAsync(
                http, url, target, seg.From, seg.To, index, written, OnBytes, log, parallelCts.Token))
            .ToList();

        var watchdog = WatchAsync(() => Interlocked.Read(ref downloaded), parallelCts, stopWatchdog.Token,
            () => stalled = 1, log);
        var all = Task.WhenAll(tasks);

        var incomplete = false;
        try
        {
            await all;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            incomplete = true;
            try { await all; } catch { }
        }

        // 下载已经结束了就别再看门：否则顺利完成的任务还要白等 20 秒，还会被误判成卡死。
        stopWatchdog.Cancel();
        try { await watchdog; } catch (OperationCanceledException) { }

        if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();

        if (incomplete || Volatile.Read(ref stalled) == 1)
        {
            var doneSoFar = written.Sum();
            log?.Invoke($"并行无进展，改为单连接续传（已完成 {doneSoFar / 1048576.0:F1} MB）");
            await FillGapsAsync(http, url, target, segments, written, OnBytes, log, token);
            progress?.Report(1);
            var reportSingle = new Report(false, 1, total, clock.Elapsed.TotalSeconds);
            log?.Invoke("续传完成: " + reportSingle.Summary);
            return reportSingle;
        }

        progress?.Report(1);
        var report = new Report(true, segments.Count, total, clock.Elapsed.TotalSeconds);
        log?.Invoke("分段完成: " + report.Summary);
        return report;
    }

    private static List<(long From, long To)> Split(long total, int parts)
    {
        var list = new List<(long From, long To)>(parts);
        var span = total / parts;
        for (var i = 0; i < parts; i++)
        {
            var from = i * span;
            var to = i == parts - 1 ? total - 1 : from + span - 1;
            list.Add((from, to));
        }
        return list;
    }

    /// <summary>整体进度看门狗：<see cref="WatchdogSeconds"/> 秒没有任何新字节就掐掉所有分片。</summary>
    private static async Task WatchAsync(
        Func<long> readTotal,
        CancellationTokenSource transfer,
        CancellationToken stop,
        Action onStall,
        Action<string>? log)
    {
        var last = readTotal();
        var lastChange = Stopwatch.StartNew();
        try
        {
            while (!stop.IsCancellationRequested && !transfer.IsCancellationRequested)
            {
                await Task.Delay(2000, stop);
                var now = readTotal();
                if (now != last)
                {
                    last = now;
                    lastChange.Restart();
                    continue;
                }
                if (lastChange.Elapsed.TotalSeconds < WatchdogSeconds) continue;
                log?.Invoke($"整体 {WatchdogSeconds} 秒没有新字节，判定并行不可用");
                onStall();
                transfer.Cancel();
                return;
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>用 Range: bytes=0-0 问一句支不支持分段、总共多大。</summary>
    private static async Task<(bool Ranged, long Total)> ProbeAsync(HttpClient http, string url, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentRange is { HasLength: true, Length: { } length } && length > 0)
                return (true, length);
            return (false, response.Content.Headers.ContentLength ?? 0);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return (false, 0);
        }
    }

    /// <summary>拉一段。失败就从已写入的偏移重新请求，最多 <see cref="AttemptsPerChunk"/> 次。</summary>
    private static async Task PullSegmentAsync(
        HttpClient http,
        string url,
        string target,
        long from,
        long to,
        int index,
        long[] written,
        Action<int> onBytes,
        Action<string>? log,
        CancellationToken token)
    {
        var want = to - from + 1;
        long done = 0;
        var attempt = 0;

        while (done < want)
        {
            token.ThrowIfCancellationRequested();
            attempt++;
            var offset = from + done;
            try
            {
                // 看门狗：单段 25 秒收不到新字节就掐掉重来，避免一条死连接把整次更新挂住。
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
                stall.CancelAfter(TimeSpan.FromSeconds(StallSeconds));

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(offset, to);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                    throw new InvalidOperationException("源站没有返回 206，而是 " + (int)response.StatusCode);

                await using var input = await response.Content.ReadAsStreamAsync(stall.Token);
                await using var output = new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 65536, false);
                output.Seek(offset, SeekOrigin.Begin);

                var buffer = new byte[131072];
                int read;
                while ((read = await input.ReadAsync(buffer, stall.Token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    done += read;
                    written[index] = done;
                    onBytes(read);
                    if (done >= want) break;
                    stall.CancelAfter(TimeSpan.FromSeconds(StallSeconds));   // 有数据就重置
                }
                if (done >= want) break;
                throw new IOException($"分片提前结束 {done}/{want}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (attempt < AttemptsPerChunk)
            {
                log?.Invoke($"分片 {from}-{to} 卡住，第 {attempt} 次重来（已有 {done}/{want}）");
                await Task.Delay(300 * attempt, CancellationToken.None);
            }
            catch (Exception ex) when (attempt < AttemptsPerChunk)
            {
                log?.Invoke($"分片 {from}-{to} 第 {attempt} 次失败（已有 {done}/{want}）: {ex.GetType().Name} {ex.Message}");
                await Task.Delay(400 * attempt, CancellationToken.None);
            }
        }
    }

    /// <summary>单连接按缺口依次补齐（并行不可用时的兜底）。</summary>
    private static async Task FillGapsAsync(
        HttpClient http,
        string url,
        string target,
        List<(long From, long To)> segments,
        long[] written,
        Action<int> onBytes,
        Action<string>? log,
        CancellationToken token)
    {
        for (var i = 0; i < segments.Count; i++)
        {
            var from = segments[i].From + written[i];
            var to = segments[i].To;
            if (from > to) continue;
            await PullSegmentAsync(http, url, target, from, to, i, written, onBytes, log, token);
        }
    }

    /// <summary>单连接整包下载：源站不支持 Range、文件很小，或探测失败时用。</summary>
    private static async Task<long> SingleAsync(
        HttpClient http,
        string url,
        string target,
        long knownTotal,
        IProgress<double>? progress,
        CancellationToken token)
    {
        using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, url),
            HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? knownTotal;

        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = File.Create(target);
        var buffer = new byte[262144];
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            done += read;
            if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
        }
        progress?.Report(1);
        return done;
    }
}
