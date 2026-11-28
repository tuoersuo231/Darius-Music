using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CurrentLyrics.Services;

/// <summary>
/// 从当前歌曲的封面里取「占比较大的那个颜色」，给频谱用。
///
/// 为什么不是简单的平均色：封面常常大面积是黑边、白底、歌名文字和肤色，直接平均会得到一个
/// 发灰的中间调，柱子看起来像"掉色"。这里的做法是
/// <list type="number">
/// <item>缩到 48 px 再采样（一张 4000×4000 的封面也只有两千多个点）；</item>
/// <item>丢掉近透明、纯黑（L&lt;0.12）、纯白（L&gt;0.95）的像素；</item>
/// <item>转 OKLab（感知均匀，RGB 直接算距离会把蓝和紫判得很远）；</item>
/// <item>按色相分 12 个桶投票，权重 = 彩度 × 亮度偏好（0.62 附近给高分）；</item>
/// <item>取票数最高的桶，把亮度夹到 [0.60,0.80]、彩度夹到 [0.055,0.16]。</item>
/// </list>
/// 最后一步是必须的：封面上取到的纯黑/纯白当柱子颜色会完全看不见。
/// 灰度封面（彩度不足）返回 <see cref="Result.IsGray"/>，调用方用「封面的明度 + 用户自选色的色相」拼颜色。
/// </summary>
public static class CoverColorExtractor
{
    /// <summary>取色结果。<c>IsGray</c> 时 <c>Color</c> 无意义，只用 <c>Lightness</c>。</summary>
    public readonly record struct Result(Color Color, bool IsGray, double Lightness);

    private const int Buckets = 12;
    private const double Tau = Math.PI * 2;

    public static Result? Extract(BitmapSource? cover, double vivid = 0.35)
    {
        if (cover == null || cover.PixelWidth < 4 || cover.PixelHeight < 4) return null;
        vivid = Math.Clamp(vivid, 0, 1);          // 0 = 面积优先，1 = 鲜艳优先
        try
        {
            BitmapSource source = cover;
            double scale = Math.Min(1.0, 48.0 / Math.Max(cover.PixelWidth, cover.PixelHeight));
            if (scale < 1.0)
            {
                var scaled = new TransformedBitmap(cover, new ScaleTransform(scale, scale));
                scaled.Freeze();
                source = scaled;
            }

            var conv = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int width = conv.PixelWidth, height = conv.PixelHeight;
            int stride = width * 4;
            var pixels = new byte[stride * height];
            conv.CopyPixels(pixels, stride, 0);

            var weight = new double[Buckets];
            var sumL = new double[Buckets];
            var sumA = new double[Buckets];
            var sumB = new double[Buckets];
            int valid = 0, colorful = 0;
            double sumAllL = 0;

            for (int i = 0; i + 3 < pixels.Length; i += 4)
            {
                if (pixels[i + 3] < 32) continue;   // 透明
                double r = SrgbToLinear(pixels[i + 2] / 255.0);
                double g = SrgbToLinear(pixels[i + 1] / 255.0);
                double b = SrgbToLinear(pixels[i] / 255.0);
                ToLab(r, g, b, out double L, out double A, out double B);
                if (L < 0.12 || L > 0.95) continue;  // 黑边 / 白底

                valid++;
                sumAllL += L;

                double chroma = Math.Sqrt(A * A + B * B);
                if (chroma < 0.03) continue;         // 灰像素不参与色相投票
                colorful++;

                double hue = Math.Atan2(B, A);
                if (hue < 0) hue += Tau;
                int idx = Math.Min(Buckets - 1, (int)(hue / Tau * Buckets));

                // 中心加权：主体 / logo 通常在画面中间，四角多半是背景。
                int px = (i / 4) % width;
                int py = (i / 4) / width;
                double dx = (px + 0.5 - width / 2.0) / (width / 2.0);
                double dy = (py + 0.5 - height / 2.0) / (height / 2.0);
                double radius = Math.Min(1.0, Math.Sqrt(dx * dx + dy * dy) / 1.4142);
                double centerWeight = 1.15 - 0.55 * radius;   // 中心 1.15 → 四角 0.60

                // 0.62 明度最舒服：太暗看不清，太亮发白。（输出明度由「颜色深度」再定，这里只是排序偏好）
                double lightnessScore = 1.0 - Math.Min(1.0, Math.Abs(L - 0.62) / 0.40);
                // 「取色偏好」滑块：vivid=0 时面积说话，vivid=1 时小面积的高彩度色也能赢。
                double chromaWeight = 2.8 + 13.0 * vivid;
                double wgt = (0.25 + Math.Min(chroma, 0.30) * chromaWeight) * (0.20 + 0.80 * lightnessScore) * centerWeight;

                weight[idx] += wgt;
                sumL[idx] += L * wgt;
                sumA[idx] += A * wgt;
                sumB[idx] += B * wgt;
            }

            if (valid < 16) return null;             // 图太小或整张都被过滤掉

            // 有彩色的点太少（黑白封面、灰度照片）→ 交给调用方按"封面明度 + 自选色色相"处理。
            int best = 0;
            for (int i = 1; i < Buckets; i++)
                if (weight[i] > weight[best]) best = i;

            if (colorful < Math.Max(8, valid * 0.05) || weight[best] <= 0)
            {
                double grayL = Math.Clamp(sumAllL / valid, 0.45, 0.88);
                return new Result(Color.FromRgb(0xC7, 0x7D, 0xFF), IsGray: true, grayL);
            }

            double meanL = sumL[best] / weight[best];
            double meanA = sumA[best] / weight[best];
            double meanB = sumB[best] / weight[best];

            double meanChroma = Math.Sqrt(meanA * meanA + meanB * meanB);
            double meanHue = Math.Atan2(meanB, meanA);
            // 封面主色的彩度往往偏低（照片、画作都带灰），直接拿来当柱子颜色会发闷；
            // 提一点彩度并给个下限，保证在深色 UI 上还能看出"是哪个颜色"。
            double outChroma = Math.Clamp(meanChroma * (1.15 + 0.55 * vivid), 0.07, 0.21);
            double outL = Math.Clamp(meanL, 0.60, 0.80);
            double outA = Math.Cos(meanHue) * outChroma;
            double outB = Math.Sin(meanHue) * outChroma;

            ToSrgb(outL, outA, outB, out double lr, out double lg, out double lb);
            var color = Color.FromRgb(
                (byte)Math.Round(Math.Clamp(lr, 0, 1) * 255),
                (byte)Math.Round(Math.Clamp(lg, 0, 1) * 255),
                (byte)Math.Round(Math.Clamp(lb, 0, 1) * 255));
            return new Result(color, IsGray: false, outL);
        }
        catch
        {
            return null;
        }
    }

    // ---- sRGB ↔ OKLab（Björn Ottosson 的系数） ----

    private static double SrgbToLinear(double c) =>
        c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double LinearToSrgb(double c) =>
        c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055;

    public static void ToLab(double r, double g, double b, out double L, out double A, out double B)
    {
        double l = 0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b;
        double m = 0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b;
        double s = 0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b;
        double l3 = Math.Cbrt(l), m3 = Math.Cbrt(m), s3 = Math.Cbrt(s);
        L = 0.2104542553 * l3 + 0.7936177850 * m3 - 0.0040720468 * s3;
        A = 1.9779984951 * l3 - 2.4285922050 * m3 + 0.4505937099 * s3;
        B = 0.0259040371 * l3 + 0.7827717662 * m3 - 0.8086757660 * s3;
    }

    public static void ToSrgb(double L, double A, double B, out double r, out double g, out double b)
    {
        double l3 = L + 0.3963377774 * A + 0.2158037573 * B;
        double m3 = L - 0.1055613458 * A - 0.0638541728 * B;
        double s3 = L - 0.0894841775 * A - 1.2914855480 * B;
        double l = l3 * l3 * l3, m = m3 * m3 * m3, s = s3 * s3 * s3;
        r = LinearToSrgb(4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s);
        g = LinearToSrgb(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s);
        b = LinearToSrgb(-0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s);
    }
}
