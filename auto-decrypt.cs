#!/usr/bin/env -S dotnet --

/**
 * 批量解密：把目录里各种「伪装成别的东西」或「加了密的压缩包」还原出来。
 *
 * 用法：
 *   auto-decrypt <目录> [密码...]
 *   auto-decrypt D:\downloads                 # 只用历史密码猜
 *   auto-decrypt D:\downloads pwd1 pwd2       # 先试 pwd1、pwd2，再试历史密码
 */
// 只 include 直接依赖的模块，它们各自会 include 自己的依赖。
#:include utils/auto-decrypt.cs
#:include utils/config-holder.cs
#:include utils/file.cs
#:package Spectre.Console
#:package Spectre.Console.Cli
// 配置读写走 System.Text.Json 的反射序列化，AOT 发布时会被裁掉。
#:property PublishAot=false
#:property PublishSingleFile=true
#:property SelfContained=false
#:property RuntimeIdentifier=$(NETCoreSdkRuntimeIdentifier)
#:property DebugType=embedded
#nullable enable

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Spectre.Console;
using Spectre.Console.Cli;

// 输出被重定向时 .NET 会退回系统 ANSI 代码页（简体中文下是 GBK），中文会变成乱码。
if (Console.IsOutputRedirected)
{
	Console.OutputEncoding = new UTF8Encoding(false);
}

CommandApp<DecryptCommand> app = new();
app.Configure(config =>
{
	config.SetApplicationName("auto-decrypt");
});
return await app.RunAsync(args);

/// <summary>
/// 批量解密的命令。
/// </summary>
sealed class DecryptCommand : AsyncCommand<DecryptCommand.Settings>
{
	/// <summary>命令参数。</summary>
	public sealed class Settings : CommandSettings
	{
		[Description("要扫描的目录。")]
		[CommandArgument(0, "<directory>")]
		public required string Directory { get; init; }

		[Description("一个或多个候选密码，按顺序尝试；不传时只用配置里的历史密码。")]
		[CommandArgument(1, "[passwords]")]
		public string[]? Passwords { get; init; }

		[Description("输出根目录，默认为 <目录>/_decrypted。")]
		[CommandOption("-o|--output <DIR>")]
		public string? Output { get; init; }

		[Description("递归子目录。")]
		[CommandOption("-r|--recursive")]
		public bool Recursive { get; init; }

		[Description("级联层数：解出来的文件如果还是加密容器，最多再解几层（默认 5；1 表示只解目录里的文件）。")]
		[CommandOption("-d|--depth <N>")]
		public int? Depth { get; init; }

		[Description("只识别加密方式和结构，不落盘。")]
		[CommandOption("--dry-run")]
		public bool DryRun { get; init; }

		[Description("配置文件路径，默认为脚本目录下的 auto-decrypt.config.json。")]
		[CommandOption("--config <FILE>")]
		public string? Config { get; init; }
	}

	/// <inheritdoc/>
	protected override async Task<int> ExecuteAsync([NotNull] CommandContext context, [NotNull] Settings settings,
		CancellationToken cancellationToken)
	{
		string directory = Path.GetFullPath(settings.Directory);
		if (!Directory.Exists(directory))
		{
			AnsiConsole.MarkupLine($"[red]目录不存在：[/]{directory.EscapeMarkup()}");
			return 1;
		}
		string configPath = settings.Config
			?? Path.Combine(FileUtils.GetScriptFolder(), "auto-decrypt.config.json");
		ConfigHolder<AutoDecryptConfig> holder = new(configPath);
		AutoDecryptConfig config = holder.Config;
		int depth = Math.Max(1, settings.Depth ?? (config.MaxDepth > 0 ? config.MaxDepth : 5));
		string output = Path.GetFullPath(settings.Output ?? Path.Combine(directory, "_decrypted"));
		int maxPasswords = Math.Max(1, config.MaxPasswords);
		PasswordBook book = new(config.Passwords);
		List<string> explicitPasswords = [.. (settings.Passwords ?? []).Where(p => !string.IsNullOrEmpty(p))];

		AnsiConsole.MarkupLine($"[green]扫描目录：[/]{directory.EscapeMarkup()}");
		AnsiConsole.MarkupLine($"[green]输出目录：[/]{output.EscapeMarkup()}");
		AnsiConsole.MarkupLine($"[green]密码候选：[/]{book.Candidates(explicitPasswords).Count} 个"
			+ $"（命令行 {explicitPasswords.Count} 个，历史 {book.History.Count} 个）");
		AnsiConsole.MarkupLine($"[green]级联层数：[/]{depth}"
			+ (settings.DryRun ? "（只识别，不落盘）" : "，解完一层就删掉中间产物（源文件不动）"));
		AnsiConsole.WriteLine();

		AutoDecryptEngine engine = new(book);
		AutoDecryptReport report = await engine.RunAsync(new AutoDecryptOptions
		{
			Directory = directory,
			OutputDirectory = output,
			Recursive = settings.Recursive,
			MaxDepth = depth,
			Passwords = explicitPasswords,
			DryRun = settings.DryRun,
		}, message => AnsiConsole.MarkupLine($"[grey]{message.EscapeMarkup()}[/]"), cancellationToken);

		if (report.Rows.Count > 0)
		{
			Table table = new Table().Border(TableBorder.Rounded)
				.AddColumn("源文件")
				.AddColumn("加密方式")
				.AddColumn("密码")
				.AddColumn("结果")
				.AddColumn("输出 / 说明");
			foreach (AutoDecryptRow row in report.Rows)
			{
				string color = row.Status switch
				{
					"成功" => "green",
					"失败" => "red",
					_ => "grey",
				};
				string last = string.IsNullOrEmpty(row.Output) ? row.Note : row.Output;
				table.AddRow(
					row.Source.EscapeMarkup(),
					row.Mechanism.EscapeMarkup(),
					row.Password.EscapeMarkup(),
					$"[{color}]{row.Status.EscapeMarkup()}[/]",
					last.EscapeMarkup());
			}
			AnsiConsole.Write(table);
		}
		else
		{
			AnsiConsole.MarkupLine("[yellow]目录里没有找到可处理的文件。[/]");
		}

		AnsiConsole.WriteLine();
		AnsiConsole.MarkupLine($"成功 [green]{report.Succeeded}[/]，失败 [red]{report.Failed}[/]，"
			+ $"跳过 [grey]{report.Skipped}[/]");
		if (report.Cleaned > 0)
		{
			AnsiConsole.MarkupLine($"[green]已删掉 {report.Cleaned} 个中间产物[/]（源文件未动）");
		}
		if (book.Changed && !settings.DryRun)
		{
			// 跑完了统一写一次：解开的密码记进历史（带使用次数），超上限的按 LRU 淘汰。
			// 上限不是硬要求：只在写配置时裁，读到超量的配置照样全拿去当候选。
			int evicted = book.Trim(maxPasswords);
			config.Passwords = [.. book.History];
			holder.Save();
			string message = report.Remembered > 0
				? $"已把 {report.Remembered} 个新密码记入历史"
				: "已更新历史密码的使用次数";
			if (evicted > 0)
			{
				message += $"，按 LRU 淘汰了 {evicted} 个";
			}
			AnsiConsole.MarkupLine($"[green]{message}：[/]{configPath.EscapeMarkup()}");
		}
		if (report.HasFailure)
		{
			// 提示里带 <密码> 这种尖括号，必须整段转义，否则会被 Spectre 当成 markup 标签。
			string hint = $"auto-decrypt \"{directory}\" <密码>";
			AnsiConsole.MarkupLine("[yellow]有文件没解开。可以带上密码再跑一次：[/]" + hint.EscapeMarkup());
		}
		return report.HasFailure ? 1 : 0;
	}
}
