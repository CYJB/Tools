using System.Text.Json;

namespace AutoDecryptTests;

/// <summary>
/// 历史密码的 LRU 与次数统计（<c>PasswordBook</c>），以及配置格式的兼容性（<c>PasswordUsageConverter</c>）。
/// </summary>
public sealed class PasswordBookTests
{
	/// <summary>新密码记在最前面，次数从 1 开始。</summary>
	[Fact]
	public void RemembersNewPassword()
	{
		PasswordBook book = new();

		Assert.True(book.Remember("pwd"));

		Assert.True(book.Changed);
		Assert.Equal(1, book.Recalled);
		PasswordUsage usage = Assert.Single(book.History);
		Assert.Equal("pwd", usage.Password);
		Assert.Equal(1, usage.Uses);
	}

	/// <summary>老密码再命中只加次数并挪到最前面，不算新密码。</summary>
	[Fact]
	public void CountsReuseAndKeepsMostRecentFirst()
	{
		PasswordBook book = new([
			new PasswordUsage { Password = "old", Uses = 2 },
			new PasswordUsage { Password = "older", Uses = 5 },
		]);

		Assert.False(book.Remember("older"));

		Assert.Equal(new[] { "older", "old" }, book.History.Select(item => item.Password).ToArray());
		Assert.Equal(6, book.History[0].Uses);
		Assert.Equal(2, book.History[1].Uses);
	}

	/// <summary>老配置读进来的条目次数是 0，再命中就从 1 开始，仍算「已存在」。</summary>
	[Fact]
	public void ReuseOfLegacyEntryStartsFromZero()
	{
		PasswordBook book = new([new PasswordUsage { Password = "legacy" }]);

		Assert.False(book.Remember("legacy"));

		Assert.Equal(1, book.History[0].Uses);
	}

	/// <summary>超出上限时淘汰末尾（最近最少用的），返回淘汰个数。</summary>
	[Fact]
	public void EvictsLeastRecentlyUsedBeyondLimit()
	{
		PasswordBook book = new([
			new PasswordUsage { Password = "a" },
			new PasswordUsage { Password = "b" },
			new PasswordUsage { Password = "c" },
			new PasswordUsage { Password = "d" },
		]);

		// 再用一下 c，它排到最前面，d 就成了最久没用的那个。
		book.Remember("c");
		Assert.Equal(1, book.Trim(3));
		Assert.Equal(new[] { "c", "a", "b" }, book.History.Select(item => item.Password).ToArray());

		// 已经在上限内，再裁没有变化。
		Assert.Equal(0, book.Trim(3));
	}

	/// <summary>候选：命令行在前、历史在后，去重且跳过空值。</summary>
	[Fact]
	public void BuildsCandidatesInOrder()
	{
		PasswordBook book = new([new PasswordUsage { Password = "h1" }, new PasswordUsage { Password = "h2" }]);

		Assert.Equal(new[] { "p1", "h1", "h2" }, book.Candidates(["p1", "h1", ""]).ToArray());
	}

	/// <summary>构造时丢掉空密码和重复项（手改过的配置可能带）。</summary>
	[Fact]
	public void SkipsEmptyAndDuplicateEntries()
	{
		PasswordBook book = new([
			new PasswordUsage { Password = "first", Uses = 2 },
			new PasswordUsage { Password = "" },
			new PasswordUsage { Password = "first", Uses = 9 },
		]);

		PasswordUsage usage = Assert.Single(book.History);
		Assert.Equal("first", usage.Password);
		Assert.Equal(2, usage.Uses);
	}

	/// <summary>老配置里的纯字符串数组照样能读，次数当 0，上限取默认值。</summary>
	[Fact]
	public void ReadsLegacyStringEntries()
	{
		AutoDecryptConfig config = JsonSerializer.Deserialize<AutoDecryptConfig>(
			"""{ "Passwords": ["coop", "RLFD"], "MaxDepth": 3 }""")!;

		Assert.Equal(new[] { "coop", "RLFD" }, config.Passwords.Select(item => item.Password).ToArray());
		Assert.All(config.Passwords, item => Assert.Equal(0, item.Uses));
		Assert.Equal(3, config.MaxDepth);
		Assert.Equal(100, config.MaxPasswords);
	}

	/// <summary>新格式带次数，写回去还是对象；次数为 0 的不写 Uses。</summary>
	[Fact]
	public void RoundTripsUsageEntries()
	{
		AutoDecryptConfig config = new()
		{
			Passwords = [new PasswordUsage { Password = "used", Uses = 4 }, new PasswordUsage { Password = "fresh" }],
		};

		string json = JsonSerializer.Serialize(config);

		Assert.Contains("""{"Password":"used","Uses":4}""", json);
		Assert.Contains("""{"Password":"fresh"}""", json);

		AutoDecryptConfig back = JsonSerializer.Deserialize<AutoDecryptConfig>(json)!;
		Assert.Equal(new[] { "used", "fresh" }, back.Passwords.Select(item => item.Password).ToArray());
		Assert.Equal(4, back.Passwords[0].Uses);
		Assert.Equal(0, back.Passwords[1].Uses);
	}
}
