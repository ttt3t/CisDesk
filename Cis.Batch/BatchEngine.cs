using Cis.Codecs;
using Cis.Core;
using Cis.Storage;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Cis.Batch;

/// <summary>
/// Frozen batch membership, bounded scheduling and per-frame checkpoints. No UI dependencies.
/// </summary>
public sealed class BatchEngine(Catalog catalog) : IDisposable
{
	readonly ManualResetEventSlim gate = new(true);
	int opened;
	readonly System.Collections.Concurrent.ConcurrentDictionary<string,int> reusedTests = new();
	public IReadOnlyDictionary<string,int> ReusedTests => this.reusedTests;
	int reclassified;
	int reused;

	public int Opened => this.opened;
	public bool Paused => !this.gate.IsSet;
	public int Reused => this.reused;
	public int Reclassified => this.reclassified;
	public void Dispose() => this.gate.Dispose();

	// Validate the revision before presenting coordinates, even if a file was replaced without changing its timestamp.
	public static Frame Preview(ResultRow row, Recipe recipe, int index, CancellationToken ct)
	{
		using var stream = File.OpenRead(row.PathName);
		if (row.Issue.Length != 0 || stream.Length != row.Bytes || File.GetLastWriteTimeUtc(row.PathName).Ticks != row.Stamp
			|| row.Hash is not null && Convert.ToHexString(SHA256.HashData(stream)) != row.Hash)
			throw new InvalidDataException("源文件已变化，保留历史结果，隐藏旧标注");
		return FrameDecoder.Decode(stream, row.PathName, recipe.Input, index, ct);
	}

	public long Rejudge(long parent, Recipe next, IReadOnlyList<ResultRow> rows, CancellationToken ct)
	{
		this.reusedTests.Clear();
		this.opened = 0;
		this.reused = 0;
		this.reclassified = 0;
		var run = catalog.Rejudge(parent, next, rows, ct);
		this.reused = rows.Sum(r => r.Frames ?? 0);
		return run;
	}

	public async Task<long> RunAsync(long runId, int workers, Action<BatchProgress>? progress, CancellationToken ct, bool force = false)
	{
		// write only light descriptors to the bounded channel
		this.reusedTests.Clear();
		this.opened = 0;
		this.reused = 0;
		this.reclassified = 0;
		this.gate.Set();
		var finished = 0;
		var failed = 0;
		var total = 0;
		var queue = Channel.CreateBounded<ResultRow>(new BoundedChannelOptions(16) { SingleWriter = true });
		using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
		var token = stop.Token;
		catalog.Resume(runId);
		var producer = Task.Run(async () =>
		{
			try
			{
				for (var offset = 0; ; offset += 200)
				{
					var page = catalog.Query(runId, new(), offset, 200, offset == 0);
					if (offset == 0)
						total = page.Count;
					foreach (var row in page.Rows)
					{
						token.ThrowIfCancellationRequested();
						if (row.Status == "排队")
							await queue.Writer.WriteAsync(row, token);
						else
							Interlocked.Increment(ref finished);
					}
					if (offset + page.Rows.Count >= total)
						break;
				}
			}
			finally
			{
				queue.Writer.TryComplete();
			}
		}, token);

		// a cancelled task publishes no partial file summary, committed frames remain reusable
		try
		{
			var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(workers, 1, catalog.WorkerLimit(runId)), CancellationToken = token };
			await Parallel.ForEachAsync(queue.Reader.ReadAllAsync(token), options, (row, cancellation) =>
			{
				this.gate.Wait(cancellation);
				var plan = Recipe.Parse(row.Plan!);
				var error = "";
				var status = "无效";
				if (row.Issue.Length != 0)
				{
					error = row.Issue;
					status = row.Issue is "源离线" or "源已变化" or "旧修订" ? row.Issue : "无效";
				}
				else if (row.Raw && (plan.Input is null || plan.Input.CfaAtFileOrigin == "UNKNOWN"))
				{
					error = "请先确认 RAW 解析模板";
					status = "模板待确认";
				}
				else
				{
					try
					{
						this.Process(row, plan, force, cancellation);
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
						or OverflowException or ImageMagick.MagickException)
					{
						error = ex.Message;
						if (ex.Message == "源已变化")
							status = ex.Message;
					}
				}
				if (error.Length > 0)
				{
					catalog.Fail(runId, row.Id, status, error);
					Interlocked.Increment(ref failed);
				}
				var n = Interlocked.Increment(ref finished);
				progress?.Invoke(new(runId, n, total, this.reused, failed, row.Name));
				return ValueTask.CompletedTask;
			});
			await producer;
			ct.ThrowIfCancellationRequested();
			catalog.End(runId, "已完成");
			return runId;
		}
		catch
		{
			stop.Cancel();
			catalog.End(runId, ct.IsCancellationRequested ? "已取消" : "中断");
			throw;
		}
	}

	void Process(ResultRow row, Recipe plan, bool force, CancellationToken ct)
	{
		// the digest is over the exact handle used for decoding
		var file = new FileInfo(row.PathName);
		if (file.Length != row.Bytes || file.LastWriteTimeUtc.Ticks != row.Stamp)
			throw new InvalidDataException("源已变化");
		if (file.Length > 4L * 1024 * 1024 * 1024)
			throw new InvalidDataException("源文件超过 4 GiB 限制");
		Interlocked.Increment(ref this.opened);
		using var stream = file.OpenRead();
		var n = row.Raw ? plan.Input!.ResolveFrames(stream.Length) : 1;
		var hash = Convert.ToHexString(SHA256.HashData(stream));
		if (row.Hash is not null && row.Hash != hash)
			throw new InvalidDataException("源已变化");
		if (row.Hash is null)
			catalog.RecordHash(row.Revision, hash);

		// identical contents reuse measurements, never the judgment of another recipe
		var frames = new List<MeasuredFrame>(n);
		for (var index = 0; index < n; ++index)
		{
			ct.ThrowIfCancellationRequested();
			var key = $"{hash}/{row.MeasureKey}/{index}";
			if (force)
				key += $"/force/{row.RunId}";
			var metrics = catalog.Lookup(key);
			AnalysisResult? result = null;
			if (metrics is null && !force && plan.Tests is null && row.Raw && row.Hash is not null && plan.Scene == "flat")
			{
				var previous = catalog.ParentFrame(row.RunId, row.Id, index);
				if (previous.Key is not null)
				{
					result = Analyzer.Reclassify(catalog.Load(previous.Key), Recipe.Parse(previous.Json!), plan, ct);
					if (result is not null)
					{
						metrics = result.Metrics;
						Interlocked.Increment(ref this.reclassified);
					}
				}
			}
			if (metrics is null)
			{
				var data = FrameDecoder.Decode(stream, row.PathName, plan.Input, index, ct);
				var previous = !force && row.Raw && plan.Tests is not null && row.Hash is not null
					? catalog.PreviousResult(row, index) : null;
				result = Analyzer.Analyze(data, plan, ct, previous, id => this.reusedTests.AddOrUpdate(id, 1, (_, n) => n + 1));
				metrics = result.Metrics;
			}
			else if (result is null)
				Interlocked.Increment(ref this.reused);
			var verdict = metrics.JudgePlan(plan);
			var measured = new MeasuredFrame(key, index, metrics, verdict);
			catalog.CommitFrame(row.RunId, row.Id, measured, result);
			frames.Add(measured);
		}
		file.Refresh();
		if (!file.Exists || file.Length != row.Bytes || file.LastWriteTimeUtc.Ticks != row.Stamp)
			throw new InvalidDataException("源已变化");
		catalog.Finish(row.RunId, row.Id, frames);
	}

	public void TogglePause()
	{
		if (this.Paused)
			this.gate.Set();
		else
			this.gate.Reset();
	}
}
