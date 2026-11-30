#!/usr/bin/env -S dotnet --
#nullable enable

/// <summary>
/// 密码候选：命令行给的密码优先，历史密码随后，去重后保持顺序。
/// </summary>
public sealed class PasswordBook
{
	private readonly List<string> history;

	/// <summary>
	/// 用历史密码构造。
	/// </summary>
	public PasswordBook(IEnumerable<string>? history = null)
	{
		this.history = [.. (history ?? []).Where(p => !string.IsNullOrEmpty(p))];
	}

	/// <summary>历史密码（按记忆顺序，最近的在前）。</summary>
	public IReadOnlyList<string> History => history;

	/// <summary>
	/// 生成候选密码：先显式传入的，再历史密码，去掉重复和空值。
	/// </summary>
	public List<string> Candidates(IEnumerable<string>? explicitPasswords)
	{
		List<string> result = [];
		HashSet<string> seen = new(StringComparer.Ordinal);
		foreach (string? password in (explicitPasswords ?? []).Concat(history))
		{
			if (!string.IsNullOrEmpty(password) && seen.Add(password))
			{
				result.Add(password);
			}
		}
		return result;
	}

	/// <summary>
	/// 记住一个可用的密码：已存在时挪到最前面，返回是否有变化。
	/// </summary>
	public bool Remember(string password)
	{
		if (string.IsNullOrEmpty(password))
		{
			return false;
		}
		int index = history.IndexOf(password);
		if (index == 0)
		{
			return false;
		}
		if (index > 0)
		{
			history.RemoveAt(index);
		}
		history.Insert(0, password);
		return true;
	}
}

/// <summary>
/// auto-decrypt 的配置。
/// </summary>
public sealed class AutoDecryptConfig
{
	/// <summary>
	/// 历史密码。解密成功过的密码会记在这里，下次不传密码也能自动猜。
	/// </summary>
	public List<string> Passwords { get; set; } = [];

	/// <summary>
	/// 级联解密的层数：解出来的文件如果还是加密容器，最多再解几层（1 表示不再往下解）。
	/// </summary>
	public int MaxDepth { get; set; } = 5;
}
