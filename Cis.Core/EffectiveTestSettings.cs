namespace Cis.Core;

/// <summary>Resolved frame-local calibration. The original DN buffer stays intact.</summary>
public sealed record EffectiveTestSettings(TestSettings Settings, int[] Black, Area Area, Area[] Masks)
{
	public double Correct(double dn, int phase) => this.Settings.ClipBlack
		? Math.Max(0, dn - this.Black[phase]) : dn - this.Black[phase];
}
