using System;
using System.Collections.Generic;

namespace SandSim.Core.Harness;

/// <summary>One audit sample with the derived conservation checks.</summary>
public readonly record struct AuditSample(
    AuditTotals Totals,
    /// <summary>Mass - (initial + injected), kg. Should be ~0.</summary>
    double MassDriftKg,
    /// <summary>Energy - (initial + injected), J. Must not be positive beyond tolerance.</summary>
    double UnexplainedEnergyJ,
    /// <summary>Change in unexplained energy since the previous sample, J.</summary>
    double StepUnexplainedGainJ,
    /// <summary>True if this sample shows energy creation beyond tolerance.</summary>
    bool EnergyGainFlag,
    bool MassDriftFlag);

/// <summary>
/// Records audit totals over time and flags any energy that appears without
/// an injected source (architecture §2: energy may be lost, never created),
/// and any mass change not explained by injected mass.
/// </summary>
public sealed class AuditTracker
{
    private readonly List<AuditSample> _samples = new();
    private AuditTotals _initial;
    private bool _hasInitial;

    public AuditTracker(double relativeTolerance = 1e-6, double absoluteEnergyToleranceJ = 1e-6, double absoluteMassToleranceKg = 1e-9)
    {
        RelativeTolerance = relativeTolerance;
        AbsoluteEnergyToleranceJ = absoluteEnergyToleranceJ;
        AbsoluteMassToleranceKg = absoluteMassToleranceKg;
    }

    public double RelativeTolerance { get; set; }
    public double AbsoluteEnergyToleranceJ { get; set; }
    public double AbsoluteMassToleranceKg { get; set; }
    public IReadOnlyList<AuditSample> Samples => _samples;
    public int EnergyGainCount { get; private set; }
    public int MassDriftCount { get; private set; }
    public double MaxUnexplainedEnergyJ { get; private set; } = double.NegativeInfinity;
    public double MaxAbsMassDriftKg { get; private set; }
    /// <summary>Sim time of the first flagged energy gain, or NaN.</summary>
    public double FirstEnergyGainTime { get; private set; } = double.NaN;

    /// <summary>Keep at most this many samples (oldest dropped). 0 = unlimited.</summary>
    public int Capacity { get; set; }

    public void Reset()
    {
        _samples.Clear();
        _hasInitial = false;
        EnergyGainCount = 0;
        MassDriftCount = 0;
        MaxUnexplainedEnergyJ = double.NegativeInfinity;
        MaxAbsMassDriftKg = 0;
        FirstEnergyGainTime = double.NaN;
    }

    public AuditSample Record(AuditTotals t)
    {
        if (!_hasInitial)
        {
            // Baseline excludes anything already injected (normally zero at load).
            _initial = t;
            _initial.MassKg = t.MassKg - t.InjectedMassKg;
            _initial.EnergyJ = t.EnergyJ - t.InjectedEnergyJ;
            _hasInitial = true;
        }

        double massDrift = t.MassKg - (_initial.MassKg + t.InjectedMassKg);
        double unexplained = t.EnergyJ - (_initial.EnergyJ + t.InjectedEnergyJ);
        double prevUnexplained = _samples.Count > 0 ? _samples[^1].UnexplainedEnergyJ : 0;
        double stepGain = unexplained - prevUnexplained;

        double eScale = Math.Max(Math.Abs(_initial.EnergyJ) + Math.Abs(t.InjectedEnergyJ), 1.0);
        double mScale = Math.Max(Math.Abs(_initial.MassKg) + Math.Abs(t.InjectedMassKg), 1e-12);
        double eTol = Math.Max(AbsoluteEnergyToleranceJ, RelativeTolerance * eScale);
        double mTol = Math.Max(AbsoluteMassToleranceKg, RelativeTolerance * mScale);

        bool gain = stepGain > eTol || unexplained > eTol;
        bool drift = Math.Abs(massDrift) > mTol;
        if (gain)
        {
            EnergyGainCount++;
            if (double.IsNaN(FirstEnergyGainTime))
                FirstEnergyGainTime = t.SimTimeS;
        }
        if (drift)
            MassDriftCount++;
        MaxUnexplainedEnergyJ = Math.Max(MaxUnexplainedEnergyJ, unexplained);
        MaxAbsMassDriftKg = Math.Max(MaxAbsMassDriftKg, Math.Abs(massDrift));

        var s = new AuditSample(t, massDrift, unexplained, stepGain, gain, drift);
        _samples.Add(s);
        if (Capacity > 0 && _samples.Count > Capacity)
            _samples.RemoveRange(0, _samples.Count - Capacity);
        return s;
    }
}
