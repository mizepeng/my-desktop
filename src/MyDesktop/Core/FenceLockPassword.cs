using System.Security.Cryptography;
using System.Text;

namespace MyDesktop.Core;

/// <summary>
/// 分区密码锁的密码校验：配置里只存「pbkdf2-sha256$迭代次数$盐$校验值」（盐和校验值是 Base64），不存明文。
/// </summary>
static class FenceLockPassword
{
	const string Scheme = "pbkdf2-sha256";
	const int Iterations = 200_000;
	const int SaltSize = 16;
	const int HashSize = 32;

	/// <summary>
	/// 给密码生成要存进配置的校验串（每次随机加盐）。
	/// </summary>
	public static string Hash(string password)
	{
		var salt = RandomNumberGenerator.GetBytes(SaltSize);
		var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, HashSize);
		return $"{Scheme}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
	}

	/// <summary>
	/// 密码是否和存着的校验串对得上；校验串格式不对时抛异常（配置被改坏了，不能当成「密码错误」糊过去）。
	/// </summary>
	public static bool Verify(string password, string stored)
	{
		var parts = stored.Split('$');
		if (parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], out int iterations) || iterations <= 0)
		{
			throw new FormatException("分区密码锁的密码校验值格式不对");
		}
		var salt = Convert.FromBase64String(parts[2]);
		var expected = Convert.FromBase64String(parts[3]);
		var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
		return CryptographicOperations.FixedTimeEquals(actual, expected);
	}
}
