using System.Diagnostics;

namespace AutoDecryptTests;

/// <summary>
/// 文件大小正好卡在扫描块边界上的情况：块尾只剩几个字节时，步进量会算成 0，
/// 以前会在原地死循环。这里用一个「1 MB + 8 字节」的普通文件把这条路径钉住。
/// </summary>
public sealed class ScanBoundaryTests
{
	/// <summary>尾部扫描不能在块边界上原地打转。</summary>
	/// <remarks>
	/// xunit 2.9 起 <c>Timeout</c> 只对 async 用例生效，同步用例会直接报错，所以这里写成 async。
	/// </remarks>
	[Fact(Timeout = 30000)]
	public async Task TrailingScanTerminatesOnBoundarySizes()
	{
		await Task.Yield();
		string workspace = TestPaths.NewWorkspace("boundary");
		try
		{
			// 1 MB 是扫描块大小，+8 / +7 / +3 / +1 分别覆盖不同的余数。
			foreach (int extra in new[] { 8, 7, 3, 1, 0 })
			{
				string path = Path.Combine(workspace, $"plain-{extra}.bin");
				byte[] content = new byte[(1 << 20) + extra];
				for (int i = 0; i < content.Length; i++)
				{
					content[i] = (byte)(i % 251);
				}
				File.WriteAllBytes(path, content);

				Stopwatch watch = Stopwatch.StartNew();
				ArchiveProbe probe = ArchiveProber.Probe(new DecryptUnit { BaseName = "plain", Files = [path] });
				watch.Stop();
				Assert.Equal(ContainerKind.Unknown, probe.Kind);
				Assert.True(watch.ElapsedMilliseconds < 10000, $"扫描 {content.Length} 字节用了 {watch.ElapsedMilliseconds} ms");
			}
		}
		finally
		{
			TestPaths.Cleanup(workspace);
		}
	}
}
