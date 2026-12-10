using ASCliper.Core.Models;

namespace ASCliper.Core.Analysis;

public enum TransitionDecisionKind
{
    KeepAsmr,
    RemoveResidue,
    Uncertain
}

public sealed record TransitionDecision(TransitionDecisionKind Kind, string Reason);

/// <summary>
/// 音色突降过渡复核器（1:1 对齐 transitions.py：保护低频 ASMR，仅在前后 ASMR 且内部全为背景残留时确认中断）。
/// </summary>
public static class TransitionResidueVerifier
{
    public static bool IsPositiveAsmrContext(AcousticWindowRecord a, SemanticWindowScores s)
    {
        if (a.Quiet || AcousticEventRules.IsStrongVoice(a)) return false;
        var target = MathF.Max(MathF.Max(s.Mouth, s.Surface), MathF.Max(s.Tapping, s.Heartbeat));
        var rival = MathF.Max(s.Speech, MathF.Max(s.Break, s.Other));
        if (target < 0.17f || target - rival < 0.005f) return false;
        var supported = a.Texture >= 0.035f || (target >= 0.30f && target - rival >= 0.08f);
        return supported && MathF.Max(a.Expressive, MathF.Max(a.Impact, a.LoudLaugh)) < 0.30f;
    }

    public static bool IsNonAsmrResidue(AcousticWindowRecord a, SemanticWindowScores s)
    {
        var target = MathF.Max(MathF.Max(s.Mouth, s.Surface), MathF.Max(s.Tapping, s.Heartbeat));
        var texture = new[] { a.Texture, a.Mouth, a.Heartbeat, a.Tapping, a.SoftLaugh }.Max();
        var rival = MathF.Max(target, MathF.Max(s.Speech, s.Break));

        return s.Background >= 0.23f
               && s.Background >= s.Other - 1e-6f
               && s.Background - rival >= 0.055f
               && target < 0.23f
               && texture < 0.12f;
    }

    public static TransitionDecision? CheckAcousticVeto(IReadOnlyList<AcousticWindowRecord> probes)
    {
        if (probes.Count < 3) return new TransitionDecision(TransitionDecisionKind.Uncertain, "缺少完整的前后声音上下文");

        var before = probes[0];
        var after = probes[1];
        var body = probes.Skip(2).ToList();

        if (body.Any(r => new[] { r.Mouth, r.Heartbeat, r.Tapping, r.SoftLaugh }.Max() >= 0.20f))
            return new TransitionDecision(TransitionDecisionKind.KeepAsmr, "基础声音分类仍检出明确动作，保留过渡候选");

        if (body.Any(r => new[] { r.Texture, r.Mouth, r.Heartbeat, r.Tapping, r.SoftLaugh }.Max() >= 0.12f))
            return new TransitionDecision(TransitionDecisionKind.Uncertain, "内部仍有声音动作证据，不作为背景残留删除");

        foreach (var edge in new[] { before, after })
        {
            if (edge.Quiet || AcousticEventRules.IsStrongVoice(edge) || edge.Texture < 0.035f
                || MathF.Max(edge.Expressive, MathF.Max(edge.Impact, edge.LoudLaugh)) >= 0.30f)
            {
                return new TransitionDecision(TransitionDecisionKind.Uncertain, "前后缺少稳定 ASMR 的基础声学证据");
            }
        }

        return null;
    }

    public static TransitionDecision Decide(IReadOnlyList<(AcousticWindowRecord Acoustic, SemanticWindowScores Semantic)> probes)
    {
        if (probes.Count < 3)
            return new TransitionDecision(TransitionDecisionKind.Uncertain, "缺少完整的前后声音上下文");

        var (beforeA, beforeS) = probes[0];
        var (afterA, afterS) = probes[1];
        var body = probes.Skip(2).ToList();

        if (body.Any(p => IsPositiveAsmrContext(p.Acoustic, p.Semantic)
                          || new[] { p.Acoustic.Mouth, p.Acoustic.Heartbeat, p.Acoustic.Tapping, p.Acoustic.SoftLaugh }.Max() >= 0.20f))
        {
            return new TransitionDecision(TransitionDecisionKind.KeepAsmr, "低频阶段仍有 ASMR 动作或允许保留声音的证据");
        }

        if (!IsPositiveAsmrContext(beforeA, beforeS) || !IsPositiveAsmrContext(afterA, afterS))
            return new TransitionDecision(TransitionDecisionKind.Uncertain, "尚未确认前后为稳定 ASMR 动作");

        if (body.All(p => IsNonAsmrResidue(p.Acoustic, p.Semantic)))
            return new TransitionDecision(TransitionDecisionKind.RemoveResidue, "频谱突降后持续背景残留，内部窗口均无有效 ASMR，随后恢复 ASMR");

        return new TransitionDecision(TransitionDecisionKind.Uncertain, "内部声音证据不足或存在混合动作，记录为待确认");
    }
}
