using Cis.Core;

namespace Cis.Storage;

public sealed class BatchRun
{
	public long Id { get; set; }
	public long Parent { get; set; }
	public string Created { get; set; } = "";
	public string Title { get; set; } = "";
	public string Json { get; set; } = "";
	public string State { get; set; } = "";
	public int Total { get; set; }
	public int Finished { get; set; }
	public string Display => $"#{this.Id}  {this.Title}  ·  {this.State}  {this.Finished}/{this.Total}";
}
