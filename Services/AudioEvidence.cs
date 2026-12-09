using CurrentLyrics.Models;

namespace CurrentLyrics.Services;

/// <summary>
/// 音频证据：从**正在播的这一版录音**里取"哪里有人在开口唱"，再问一句"这份歌词的行首对不对得上"。
///
/// 这是整条链里唯一不靠推断的判据。前面那些（文字像不像、斜率、时长差）全都拿另一份歌词当参照，
/// 一旦参照本身是错的版本（网易云挂的是专辑版、你放的是单曲版），判据就全体失效。音频不会撒谎。
///
/// 做法很朴素，也足够稳：
/// <list type="number">
/// <item>16 kHz 单声道 → 300–3400 Hz 带通（人声基频和共振峰都在这条带里）。</item>
/// <item>20 ms 窗 / 10 ms 跳，算每帧能量；起音强度 = 能量的正差分（只在"突然变响"时给分）。</item>
/// <item>把歌词每一行的起点做成冲激串，和起音包络做±2 秒的滑动匹配，取峰值。</item>
/// </list>
/// 同一版录音：行首密集落在起音上，<c>Hit</c> 通常 0.6~0.9。
/// 异版录音：行首和起音基本无关，<c>Hit</c> 落在背景水平（0.3 左右），且最优偏移会跳到一个奇怪的值。
/// </summary>
public static class AudioEvidence
{
    /// <summary>扫偏移的范围：±2 秒足够覆盖"引子长度不同"这类差异。</summary>
    public const int MaxShiftMs = 2000;

    /// <summary>偏移搜索步长。</summary>
    private const int ShiftStepMs = 20;

    /// <summary>一行只在自己的起点附近 ±<see cref="LineWindowMs"/> 内找起音，避免"总能碰到一个"。*</summary>
    private const int LineWindowMs = 120;

    /// <summary>
    /// 行级能量对比度：**每一句歌词自己的区间里，人声带能量是不是明显高于它前后的空隙**。
    ///
    /// 这是整套音频判据里唯一实测有效的那个。起音互相关（见 <see cref="Score"/>）在真歌上
    /// 分辨力不足 —— 把歌词整体平移 30 秒，z 只从 2.3 掉到 2.0，因为鼓和贝斯让任何时刻附近都有
    /// 能量跃变。而这条判据问的是完全不同的问题：**这首歌在这些行的时间点上，到底有没有人在唱。**
    ///
    /// 唱段之间必然有换气/间奏，所以正确对齐的歌词，其区间内的能量应当稳定高于区间外的相邻空隙；
    /// 错误对齐时行区间和"唱/不唱"的边界毫无关系，对比度就会退化成噪声（≈0）。
    ///
    /// 返回各行的中位数对比度（−1..1）与正值占比。经验上正确对齐 ≥ 0.10、正值占比 ≥ 0.7。
    /// </summary>
    public static ContrastResult LineContrast(LyricDocument doc, float[] energy)
    {
        if (doc.Lines.Count < 8 || energy.Length < 200) return ContrastResult.None;

        var values = new List<double>(doc.Lines.Count);
        foreach (var line in doc.Lines)
        {
            if (line.Text.Trim().Length < 2) continue;
            long start = line.StartMs, end = Math.Max(line.EndMs, line.StartMs + 300);
            if (end - start < 400) continue;

            // 区间内避开两端各 150 ms：句首常有气口，句尾常已经收声。
            double inside = Mean(energy, start + 150, end - 150);
            double before = Mean(energy, start - 400, start - 60);
            double after = Mean(energy, end + 60, end + 400);
            double outside = (before + after) / 2;
            if (inside <= 0 && outside <= 0) continue;

            values.Add((inside - outside) / (inside + outside + 1e-6));
        }
        if (values.Count < 6) return ContrastResult.None;

        var sorted = values.OrderBy(v => v).ToList();
        double median = sorted[sorted.Count / 2];
        double positive = values.Count(v => v > 0) / (double)values.Count;
        return new ContrastResult(median, positive, values.Count);
    }

    private static double Mean(float[] energy, long fromMs, long toMs)
    {
        int from = Math.Max(0, (int)(fromMs / AudioFacts.HopMs));
        int to = Math.Min(energy.Length - 1, (int)(toMs / AudioFacts.HopMs));
        if (to < from) return 0;
        double sum = 0;
        for (int f = from; f <= to; f++) sum += energy[f];
        return sum / (to - from + 1);
    }

    public readonly record struct ContrastResult(double Median, double Positive, int Lines)
    {
        public static ContrastResult None => new(0, 0, 0);
        public bool Usable => Lines >= 6;
    }

    public readonly record struct Result(double Hit, double Edge, long OffsetMs, double Score)
    {
        /// <summary>峰值相对整条平移曲线的显著性（标准差倍数）。≈1.5 是随机水平。</summary>
        public double Z { get; init; }

        public static Result None => new(0, 0, 0, 0);
    }

    // ---------- 包络 ----------

    /// <summary>
    /// 人声带能量包络（RMS，10 ms 一帧）与它的正差分（起音）。
    /// </summary>
    public static (float[] Energy, float[] Onsets) Envelopes(float[] pcm, int rate)
    {
        if (pcm.Length < rate / 2) return (Array.Empty<float>(), Array.Empty<float>());

        var filtered = BandPass(pcm, rate, 300, 3400);

        int hop = rate / 1000 * AudioFacts.HopMs;
        int window = hop * 2;
        if (hop <= 0 || window <= 0) return (Array.Empty<float>(), Array.Empty<float>());
        int frames = (filtered.Length - window) / hop;
        if (frames < 20) return (Array.Empty<float>(), Array.Empty<float>());

        var energy = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            int start = f * hop;
            double sum = 0;
            for (int i = 0; i < window; i++)
            {
                double v = filtered[start + i];
                sum += v * v;
            }
            energy[f] = (float)Math.Sqrt(sum / window);
        }

        // 起音 = 正差分。歌词行首通常落在"能量开始上升"的那一帧，不是能量最高那一帧。
        var onsets = new float[frames];
        for (int f = 1; f < frames; f++)
        {
            double delta = energy[f] - energy[f - 1];
            onsets[f] = delta > 0 ? (float)delta : 0f;
        }

        // 起音归一化到均值≈1，阈值就与音量无关；能量保持原值（对比度判据用比值，也不需要归一化）。
        double total = 0;
        for (int f = 0; f < frames; f++) total += onsets[f];
        double mean = total / frames;
        if (mean > 1e-6)
            for (int f = 0; f < frames; f++) onsets[f] = (float)(onsets[f] / mean);
        return (energy, onsets);
    }

    /// <summary>起音强度包络（已归一化到均值≈1）。返回空数组表示这段音频没法用（太短/全静音）。</summary>
    public static float[] Onsets(float[] pcm, int rate) => Envelopes(pcm, rate).Onsets;

    /// <summary>二阶 RBJ 带通（恒定裙边增益）。够用且无依赖。</summary>
    private static float[] BandPass(float[] pcm, int rate, double lowHz, double highHz)
    {
        double center = Math.Sqrt(lowHz * highHz);
        double bandwidth = highHz - lowHz;
        double omega = 2 * Math.PI * center / rate;
        double alpha = Math.Sin(omega) / (2 * center / bandwidth);
        double cos = Math.Cos(omega);
        double a0 = 1 + alpha;

        double b0 = alpha / a0;
        double b1 = 0;
        double b2 = -alpha / a0;
        double a1 = -2 * cos / a0;
        double a2 = (1 - alpha) / a0;

        var output = new float[pcm.Length];
        double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
        for (int i = 0; i < pcm.Length; i++)
        {
            double x0 = pcm[i];
            double y0 = b0 * x0 + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
            output[i] = (float)y0;
            x2 = x1; x1 = x0;
            y2 = y1; y1 = y0;
        }
        return output;
    }

    // ---------- 打分 ----------

    /// <summary>
    /// 把歌词行首和起音包络对齐，返回最佳偏移与**显著性**。
    ///
    /// 关键点：不能只看"最优位置命中多少"。起音包络在任何时刻都有波动，随便挑一个时间点
    /// 附近总能找到"一个起音"，于是命中率会饱和到 1.0 —— 实测把同一份歌词整体平移 30 秒，
    /// 命中率只从 1.000 掉到 0.981，完全不能用来判别。
    ///
    /// 所以真正的判据是**峰值相对于整条平移曲线的显著性**：正确对齐时，曲线会在正确偏移处
    /// 出现一个尖峰（z 通常 3~8）；异版录音在任何偏移上都一样平（z 只有 1~2，那只是 200 个
    /// 采样点里挑最大值的随机涨落）。
    /// </summary>
    public static Result Score(LyricDocument doc, float[] onsets)
    {
        if (doc.Lines.Count < 8 || onsets.Length < 200) return Result.None;

        var starts = new List<long>(doc.Lines.Count);
        foreach (var line in doc.Lines)
        {
            if (line.StartMs < 0) continue;
            var text = line.Text.Trim();
            if (text.Length < 2) continue;          // 空行、标题卡、纯符号行参与对齐只会加噪声
            starts.Add(line.StartMs);
        }
        if (starts.Count < 8) return Result.None;

        var frames = new int[starts.Count];
        for (int i = 0; i < starts.Count; i++) frames[i] = (int)(starts[i] / AudioFacts.HopMs);

        int steps = MaxShiftMs * 2 / ShiftStepMs + 1;
        var curve = new double[steps];
        double best = double.MinValue;
        int bestIndex = 0;
        for (int step = 0; step < steps; step++)
        {
            int shiftMs = -MaxShiftMs + step * ShiftStepMs;
            int shiftFrames = shiftMs / AudioFacts.HopMs;
            double sum = 0;
            int counted = 0;
            foreach (var frame in frames)
            {
                int f = frame + shiftFrames;
                if (f < 1 || f + 1 >= onsets.Length) continue;
                // ±10 ms 平滑：行首落在起音起点的 ±1 帧内都算数，但不允许"在 240 ms 里随便找峰值"。
                sum += (onsets[f - 1] + onsets[f] + onsets[f + 1]) / 3.0;
                counted++;
            }
            if (counted < starts.Count / 2) continue;
            curve[step] = sum / counted;
            if (curve[step] > best)
            {
                best = curve[step];
                bestIndex = step;
            }
        }

        var valid = curve.Where(v => v > 0).ToList();
        if (valid.Count < 10 || best <= 0) return Result.None;
        double mean = valid.Average();
        double variance = valid.Sum(v => (v - mean) * (v - mean)) / valid.Count;
        double sd = Math.Sqrt(Math.Max(variance, 1e-9));
        double z = (best - mean) / sd;

        // z≈1.5 是"纯随机涨落"的水平，z≥5 是教科书级的对齐。线性映射到 0..1，方便和别的特征加权。
        double score = Math.Clamp((z - 1.5) / 3.5, 0, 1);
        return new Result(best, mean, -MaxShiftMs + bestIndex * ShiftStepMs, score)
        {
            Z = z,
        };
    }

    private static (float Strong, float Weak) Thresholds(float[] onsets)
    {
        var sorted = (float[])onsets.Clone();
        Array.Sort(sorted);
        float Q(double p) => sorted[Math.Clamp((int)(sorted.Length * p), 0, sorted.Length - 1)];
        return (Q(0.70), Q(0.90));
    }

    private static float Near(float[] onsets, int frame, int radius)
    {
        float best = 0;
        int from = Math.Max(0, frame - radius);
        int to = Math.Min(onsets.Length - 1, frame + radius);
        for (int f = from; f <= to; f++)
            if (onsets[f] > best) best = onsets[f];
        return best;
    }

    private static bool HasStartNear(List<long> starts, long timeMs)
    {
        // starts 已按行序升序（文档解析后就排过），用二分找最近的行首。
        int lo = 0, hi = starts.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            var delta = starts[mid] - timeMs;
            if (Math.Abs(delta) <= LineWindowMs) return true;
            if (delta < 0) lo = mid + 1; else hi = mid - 1;
        }
        return false;
    }
}
