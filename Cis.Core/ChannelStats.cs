namespace Cis.Core;

public sealed record ChannelStats(string Channel, int Count, double Mean, double Sdv, double Min, double Max, int Black, int Saturated)
{
	public double? Snr => this.Mean > 0 && this.Sdv > 0 ? 20 * Math.Log10(this.Mean / this.Sdv) : null;
}
