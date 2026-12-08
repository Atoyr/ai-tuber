namespace Medoz.StageCheck;

/// <summary>口パク判定の結果。</summary>
public sealed record LipsyncVerdict(double SilentMeanDiff, double SpeakingMeanDiff, double? Ratio, bool Pass, string Reason);

/// <summary>音声経路判定の結果。</summary>
public sealed record AudioVerdict(double NoiseRms, double SpeakingRms, double? Ratio, bool Pass, string Reason);

/// <summary>
/// 画面差分と音量の判定 (docs/e2e-test-architecture.md「StageCheck」)。副作用の無い純粋関数で、ユニットテスト対象。
/// フレームは呼び出し側でグレースケール縮小 (幅 64 程度) した輝度配列として渡す。
/// </summary>
public static class MotionMetrics
{
    /// <summary>同じ大きさの輝度配列の平均絶対差 (0〜255)。大きさが違えば例外。</summary>
    public static double MeanAbsDiff(byte[] grayA, byte[] grayB)
    {
        ArgumentNullException.ThrowIfNull(grayA);
        ArgumentNullException.ThrowIfNull(grayB);
        if (grayA.Length != grayB.Length || grayA.Length == 0)
        {
            throw new ArgumentException("フレームの大きさが一致しません (同じ縮小サイズで比較してください)。");
        }
        long sum = 0;
        for (int i = 0; i < grayA.Length; i++)
        {
            sum += Math.Abs(grayA[i] - grayB[i]);
        }
        return (double)sum / grayA.Length;
    }

    /// <summary>連続するフレーム間の差分列 (n 枚なら n-1 個)。</summary>
    public static IReadOnlyList<double> ConsecutiveDiffs(IReadOnlyList<byte[]> frames)
    {
        var diffs = new List<double>();
        for (int i = 1; i < frames.Count; i++)
        {
            diffs.Add(MeanAbsDiff(frames[i - 1], frames[i]));
        }
        return diffs;
    }

    /// <summary>
    /// 発話時の平均差分が「無音時の平均差分 × ratioThreshold」を超え、かつ絶対下限 absFloor 以上なら合格。
    /// 差分が測れない (フレーム不足) 場合は不合格 (確認できないものを合格にしない)。
    /// </summary>
    public static LipsyncVerdict Judge(IReadOnlyList<double> silentDiffs, IReadOnlyList<double> speakingDiffs,
                                       double ratioThreshold = 3.0, double absFloor = 1.0)
    {
        if (silentDiffs.Count == 0 || speakingDiffs.Count == 0 ||
            silentDiffs.Concat(speakingDiffs).Any(x => !double.IsFinite(x) || x < 0))
        {
            return new LipsyncVerdict(0, 0, null, false, "フレームが不足していて差分を測れません");
        }
        double silent = silentDiffs.Average();
        double speaking = speakingDiffs.Average();
        double? ratio = silent > 0 ? speaking / silent : null;
        if (speaking < absFloor)
        {
            return new LipsyncVerdict(silent, speaking, ratio, false, $"発話中の変化が小さすぎます ({speaking:0.00} < {absFloor})");
        }
        bool pass = silent <= 0 ? speaking >= absFloor : speaking > silent * ratioThreshold;
        return new LipsyncVerdict(silent, speaking, ratio, pass,
            pass ? "発話中に画面が無音時より大きく変化しました"
                 : $"発話中の変化が無音時の {ratioThreshold} 倍を超えません (無音時も画面が動いている可能性)");
    }

    /// <summary>サンプル (-1〜1) の RMS。空なら 0。</summary>
    public static double Rms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0;
        double sum = 0;
        foreach (float s in samples)
        {
            sum += (double)s * s;
        }
        return Math.Sqrt(sum / samples.Length);
    }

    /// <summary>
    /// 再生中の RMS が無音時ノイズの ratioThreshold 倍を超え、かつ absFloor 以上なら合格 (音が実際に出力デバイスへ届いた)。
    /// </summary>
    public static AudioVerdict JudgeAudio(double noiseRms, double speakingRms, double ratioThreshold = 4.0, double absFloor = 0.005)
    {
        if (!double.IsFinite(noiseRms) || !double.IsFinite(speakingRms) || noiseRms < 0 || speakingRms < 0)
            return new(0, 0, null, false, "音量データが不正で判定できません");
        double? ratio = noiseRms > 0 ? speakingRms / noiseRms : null;
        if (speakingRms < absFloor)
        {
            return new AudioVerdict(noiseRms, speakingRms, ratio, false, $"再生中の音量が小さすぎます (RMS {speakingRms:0.0000} < {absFloor})");
        }
        bool pass = noiseRms <= 0 || speakingRms > noiseRms * ratioThreshold;
        return new AudioVerdict(noiseRms, speakingRms, ratio, pass,
            pass ? "再生中に出力デバイスの音量が上がりました"
                 : $"再生中の音量が無音時の {ratioThreshold} 倍を超えません (他の音が鳴っている可能性)");
    }

    /// <summary>
    /// WASAPI のバッファを float サンプルに変換する。32bit float と 16bit PCM に対応し、それ以外は例外。
    /// </summary>
    public static float[] ToFloatSamples(byte[] buffer, int bytes, bool isFloat, int bitsPerSample)
    {
        if (isFloat && bitsPerSample == 32)
        {
            var result = new float[bytes / 4];
            Buffer.BlockCopy(buffer, 0, result, 0, result.Length * 4);
            return result;
        }
        if (!isFloat && bitsPerSample == 16)
        {
            var result = new float[bytes / 2];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;
            }
            return result;
        }
        throw new NotSupportedException($"未対応の録音形式です ({(isFloat ? "float" : "PCM")} {bitsPerSample}bit)");
    }
}
