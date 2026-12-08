#!/usr/bin/env -S dotnet --
#nullable enable

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// 密码候选：命令行给的密码优先，历史密码随后，去重后保持顺序。
/// </summary>
/// <remarks>
/// 历史按「最近成功用过的在前」排，列表末尾就是 LRU 该淘汰的那个；每一项还记着成功用过几次。
/// 整个工具是单线程的一次批处理，所以这里不加锁，配置也只在跑完一次之后统一写一次。
/// </remarks>
public sealed class PasswordBook
{
	/// <summary>历史密码。</summary>
	private readonly List<PasswordUsage> history;

	/// <summary>
	/// 用历史密码构造：空密码和重复项会被丢掉（手改过的配置可能带）。
	/// </summary>
	public PasswordBook(IEnumerable<PasswordUsage>? history = null)
	{
		this.history = [];
		HashSet<string> seen = new(StringComparer.Ordinal);
		foreach (PasswordUsage usage in history ?? [])
		{
			if (!string.IsNullOrEmpty(usage.Password) && seen.Add(usage.Password))
			{
				this.history.Add(usage);
			}
		}
	}

	/// <summary>历史密码（最近成功用过的在前）。</summary>
	public IReadOnlyList<PasswordUsage> History => history;

	/// <summary>历史有没有变过（新密码、次数或顺序），决定跑完要不要写配置。</summary>
	public bool Changed { get; private set; }

	/// <summary>本次运行成功用到密码的次数（新密码和复用历史都算），只用来写提示文案。</summary>
	public int Recalled { get; private set; }

	/// <summary>
	/// 生成候选密码：先显式传入的，再历史密码，去掉重复和空值。
	/// </summary>
	public List<string> Candidates(IEnumerable<string>? explicitPasswords)
	{
		List<string> result = [];
		HashSet<string> seen = new(StringComparer.Ordinal);
		foreach (string? password in (explicitPasswords ?? []).Concat(history.Select(item => item.Password)))
		{
			if (!string.IsNullOrEmpty(password) && seen.Add(password))
			{
				result.Add(password);
			}
		}
		return result;
	}

	/// <summary>
	/// 记一次成功使用：次数 +1 并挪到最前面。返回它是不是一个全新的密码。
	/// </summary>
	public bool Remember(string password)
	{
		if (string.IsNullOrEmpty(password))
		{
			return false;
		}
		Changed = true;
		Recalled++;
		int index = IndexOf(password);
		if (index < 0)
		{
			history.Insert(0, new PasswordUsage { Password = password, Uses = 1 });
			return true;
		}
		PasswordUsage usage = history[index];
		usage.Uses++;
		if (index > 0)
		{
			history.RemoveAt(index);
			history.Insert(0, usage);
		}
		return false;
	}

	/// <summary>
	/// 按上限裁掉最近最少使用的（列表末尾），返回删掉的个数。
	/// </summary>
	public int Trim(int max)
	{
		if (max < 1)
		{
			max = 1;
		}
		if (history.Count <= max)
		{
			return 0;
		}
		int removed = history.Count - max;
		history.RemoveRange(max, removed);
		Changed = true;
		return removed;
	}

	/// <summary>找密码在历史里的位置，没有时返回 -1。</summary>
	private int IndexOf(string password)
	{
		for (int i = 0; i < history.Count; i++)
		{
			if (string.Equals(history[i].Password, password, StringComparison.Ordinal))
			{
				return i;
			}
		}
		return -1;
	}
}

/// <summary>
/// 一个历史密码：密码本身和它被成功用到的次数。
/// </summary>
[JsonConverter(typeof(PasswordUsageConverter))]
public sealed class PasswordUsage
{
	/// <summary>密码。</summary>
	public string Password { get; set; } = "";

	/// <summary>成功用这个密码解开东西的次数。</summary>
	public int Uses { get; set; }
}

/// <summary>
/// 历史密码条目的 JSON 转换器：新格式是 <c>{"Password":"...","Uses":3}</c>；
/// 同时认老版本配置里的纯字符串（当成次数未知的 0），免得升级后读不了旧配置。
/// </summary>
/// <remarks>
/// Cyjb 的 <c>Cyjb.Cache.LruCache</c> 能按容量淘汰，但它既不暴露枚举、也没有「使用次数」，
/// 排不出候选顺序、也没法整份写回配置，所以这里用列表自己维护 LRU 顺序。
/// </remarks>
public sealed class PasswordUsageConverter : JsonConverter<PasswordUsage>
{
	/// <inheritdoc/>
	public override PasswordUsage Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
	{
		if (reader.TokenType == JsonTokenType.String)
		{
			return new PasswordUsage { Password = reader.GetString() ?? "" };
		}
		if (reader.TokenType != JsonTokenType.StartObject)
		{
			throw new JsonException("历史密码应该是字符串或 { Password, Uses } 对象。");
		}
		PasswordUsage usage = new();
		while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
		{
			string name = reader.GetString() ?? "";
			reader.Read();
			if (string.Equals(name, nameof(PasswordUsage.Password), StringComparison.OrdinalIgnoreCase))
			{
				usage.Password = reader.TokenType == JsonTokenType.Null ? "" : reader.GetString() ?? "";
			}
			else if (string.Equals(name, nameof(PasswordUsage.Uses), StringComparison.OrdinalIgnoreCase))
			{
				usage.Uses = reader.TokenType == JsonTokenType.Null ? 0 : reader.GetInt32();
			}
			else
			{
				reader.Skip();
			}
		}
		return usage;
	}

	/// <inheritdoc/>
	public override void Write(Utf8JsonWriter writer, PasswordUsage value, JsonSerializerOptions options)
	{
		writer.WriteStartObject();
		writer.WriteString(nameof(PasswordUsage.Password), value.Password);
		// 次数为 0 的（老配置读进来的）不写，配置里干净一些。
		if (value.Uses > 0)
		{
			writer.WriteNumber(nameof(PasswordUsage.Uses), value.Uses);
		}
		writer.WriteEndObject();
	}
}

/// <summary>
/// auto-decrypt 的配置。
/// </summary>
public sealed class AutoDecryptConfig
{
	/// <summary>
	/// 历史密码。解密成功过的密码会记在这里（带成功次数），下次不传密码也能自动猜。
	/// </summary>
	public List<PasswordUsage> Passwords { get; set; } = [];

	/// <summary>
	/// 历史密码最多保留多少个：超出上限时按 LRU 淘汰最近最少用的。
	/// </summary>
	public int MaxPasswords { get; set; } = 100;

	/// <summary>
	/// 级联解密的层数：解出来的文件如果还是加密容器，最多再解几层（1 表示不再往下解）。
	/// </summary>
	public int MaxDepth { get; set; } = 5;
}
