using Cis.Core;
using Dapper;
using System.Text.Json;

namespace Cis.Storage;

public sealed partial class Catalog
{
	public void Assign(IEnumerable<long> ids, Layout? layout, string? scene)
	{
		layout?.Validate();
		var template = layout is null ? null : JsonSerializer.Serialize(layout, Recipe.Json);
		this.Write((db, tx) => db.Execute("UPDATE Asset SET Template=@template,Scene=@scene WHERE Id=@id AND Type='RAW'",
			ids.Select(id => new { id, template, scene }), tx));
	}

	public void Index(string root, bool recursive, IEnumerable<SourceEntry> files, Action<int>? progress, CancellationToken ct)
	{
		// A scan stamp is published only for the files actually visited. Interrupted scans never mark unseen files offline.
		var seen = DateTime.UtcNow.Ticks;
		long rootId = 0;
		this.Write((db, tx) =>
		{
			rootId = db.ExecuteScalar<long>("""
				INSERT INTO SourceRoot(Path,Recursive) VALUES(@root,@recursive)
				ON CONFLICT(Path) DO UPDATE SET Recursive=max(Recursive,excluded.Recursive) RETURNING Id
				""", new { root, recursive }, tx);
		});
		var count = 0;
		foreach (var group in files.Chunk(200))
		{
			ct.ThrowIfCancellationRequested();
			this.Write((db, tx) =>
			{
				foreach (var f in group)
				{
					var old = db.QuerySingleOrDefault<(long Id, long Bytes, long Stamp, string Issue)>("""
						SELECT a.Id,v.Bytes,v.Stamp,a.Issue FROM Asset a JOIN SourceRevision v ON v.Id=a.Revision
						WHERE RootId=@rootId AND RelativePath=@RelativePath
						""", new { rootId, f.RelativePath }, tx);
					var id = old.Id;
					if (id == 0)
					{
						id = db.ExecuteScalar<long>("""
							INSERT INTO Asset(RootId,RelativePath,Type,Meta) VALUES(@rootId,@RelativePath,@Type,@Meta) RETURNING Id
							""", new { rootId, f.RelativePath, f.Type, f.Meta }, tx);
					}
					if (old.Id == 0 || old.Bytes != f.Bytes || old.Stamp != f.Stamp || old.Issue == "源已变化")
					{
						var revision = db.ExecuteScalar<long>("""
							INSERT INTO SourceRevision(AssetId,Bytes,Stamp) VALUES(@id,@Bytes,@Stamp) RETURNING Id
							""", new { id, f.Bytes, f.Stamp }, tx);
						db.Execute("UPDATE Asset SET Revision=@revision,Template=NULL,Scene=NULL,Meta=@Meta WHERE Id=@id", new { id, revision, f.Meta }, tx);
					}
					db.Execute("""
						UPDATE Asset SET Seen=@seen,Issue=@Issue,Meta=json_patch(@Meta,Meta) WHERE Id=@id;
						INSERT INTO Recognition(Revision,Width,Height,Bits,Frames,DetectedFormat,LayoutSource,SceneSource,Suggestion)
						SELECT Revision,@Width,@Height,@Bits,@frames,@format,@source,@source,@Suggestion FROM Asset WHERE Id=@id
						ON CONFLICT(Revision) DO UPDATE SET Suggestion=coalesce(excluded.Suggestion,Suggestion),
							Width=coalesce(excluded.Width,Width),Height=coalesce(excluded.Height,Height),Bits=coalesce(excluded.Bits,Bits),
							Frames=coalesce(excluded.Frames,Frames),DetectedFormat=coalesce(excluded.DetectedFormat,DetectedFormat);
						""", new { id, seen, f.Issue, f.Meta, f.Width, f.Height, f.Bits, f.Suggestion, frames = f.Width.HasValue ? (int?)1 : null,
							format = f.Width.HasValue ? f.Type : null, source = f.Width.HasValue ? "文件头" : null }, tx);
				}
			});
			count += group.Length;
			progress?.Invoke(count);
		}
		ct.ThrowIfCancellationRequested();
		if (recursive)
			this.Write((db, tx) => db.Execute("UPDATE Asset SET Issue='源离线' WHERE RootId=@rootId AND Seen<>@seen", new { rootId, seen }, tx));
	}

	public void Offline(long rootId) => this.Write((db, tx) =>
		db.Execute("UPDATE Asset SET Issue='源离线' WHERE RootId=@rootId", new { rootId }, tx));

	public void Relocate(long rootId, string folder, IReadOnlyDictionary<long, long> verifiedStamps)
	{
		this.Write((db, tx) =>
		{
			db.Execute("UPDATE SourceRoot SET Path=@folder WHERE Id=@rootId", new { folder, rootId }, tx);
			db.Execute("UPDATE Asset SET Issue='源已变化' WHERE RootId=@rootId", new { rootId }, tx);
			foreach (var (id, stamp) in verifiedStamps)
			{
				db.Execute("UPDATE Asset SET Issue='' WHERE Id=@id AND RootId=@rootId", new { id, rootId }, tx);
				db.Execute("UPDATE SourceRevision SET Stamp=@stamp WHERE Id=(SELECT Revision FROM Asset WHERE Id=@id AND RootId=@rootId)",
					new { id, rootId, stamp }, tx);
			}
		});
	}

	public IReadOnlyList<(long Id, string Path, bool Recursive)> Roots()
	{
		using var db = this.Open();
		return db.Query<(long, string, bool)>("SELECT Id, Path, Recursive FROM SourceRoot ORDER BY Id").ToArray();
	}

	public void UpdateMetadata(IEnumerable<(long Id, string Meta, string? Scene)> changes) =>
		this.Write((db, tx) => db.Execute("""
				UPDATE Asset SET Meta=@Meta, Scene=CASE WHEN (SELECT SceneSource FROM Recognition WHERE Revision=Asset.Revision)='手工锁定'
					THEN Scene ELSE coalesce(@Scene,Scene) END WHERE Id=@Id;
				UPDATE Recognition SET SceneSource='清单',AutoPlan=NULL WHERE Revision=(SELECT Revision FROM Asset WHERE Id=@Id)
					AND @Scene IS NOT NULL AND coalesce(SceneSource,'')<>'手工锁定';
				""",
			changes.Select(v => new { v.Id, v.Meta, v.Scene }), tx));
}
