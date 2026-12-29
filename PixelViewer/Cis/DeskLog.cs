using global::Cis.Storage;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Carina.PixelViewer.Cis;

/// <summary>Local batch diagnostics. Never persist exception messages, arguments, source paths or sample values.</summary>
static class DeskLog
{
	internal static string PathFor(string settings) =>
		Path.Combine(settings, "Logs", $"CisDesk-{DateTime.Today:yyyyMMdd}.log");


	internal static bool Write(string settings, string stage, long runId, int done = 0, int total = 0, Exception? error = null)
	{
		try
		{
			var line = new StringBuilder();
			line.Append($"{DateTimeOffset.Now:O}  v1.4.1  {stage}  批次={runId}");
			if (total > 0)
				line.Append($"  进度={done}/{total}");
			line.Append($"  工作集={Environment.WorkingSet >> 20}MiB  托管内存={GC.GetTotalMemory(false) >> 20}MiB");
			if (error is not null)
			{
				for (var ex = error; ex is not null; ex = ex.InnerException)
				{
					line.Append($"  {ex.GetType().FullName} (0x{ex.HResult:X8})");
					if (ex is System.Data.DataException)
					{
						var field = Regex.Match(ex.Message, @"Error parsing column \d+ \((\w+)=").Groups[1].Value;
						if (Catalog.Fields.Contains(field))
							line.Append($"  列={field}");
					}
					if (ex is Microsoft.Data.Sqlite.SqliteException sqlite)
						line.Append($"  SQLite={sqlite.SqliteExtendedErrorCode}");
				}
				foreach (var frame in new StackTrace(error, false).GetFrames().Take(16))
				{
					var method = frame.GetMethod();
					line.AppendLine().Append($"    {method?.DeclaringType?.FullName}.{method?.Name}");
				}
			}
			Directory.CreateDirectory(Path.Combine(settings, "Logs"));
			File.AppendAllText(PathFor(settings), line.AppendLine().ToString());
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Trace.TraceWarning("CIS Desk diagnostics unavailable ({0}).", ex.GetType().Name);
			return false;
		}
	}
}
