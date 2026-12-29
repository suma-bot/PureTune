using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace CloudLitePlayer.Services;

/// <summary>
/// NetEase Cloud Music weapi / eapi encryption (pure managed .NET, zero external crypto dependencies).
/// </summary>
public static class NeteaseCrypto
{
    private static readonly byte[] Iv = Encoding.UTF8.GetBytes("0102030405060708");
    private static readonly byte[] PresetKey = Encoding.UTF8.GetBytes("0CoJUm6Qyw8W8jud");
    private static readonly byte[] EapiKey = Encoding.UTF8.GetBytes("e82ckenh8dichen8");
    private const string Base62Chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private const string RsaModulusHex =
        "00e0b509f6259df8642dbc35662901477df22677ec152b5ff68ace615bb7b725152b3ab17a876aea8a5aa76d2e417629ec4ee341f56135fccf695280104e0312ecbda92557c93870114af6c9d05c4f7f0c3685b7a46bee255932575cce10b424d813cfe4875d3e82047b97ddef52741d546b8e289dc6935b3ece0462db0a22b8e7";
    private const string RsaPublicKeyHex = "010001";

    public static Dictionary<string, string> EncryptWeApi(string jsonPayload)
    {
        var secretKey = GenerateRandomBase62(16);
        var secretKeyBytes = Encoding.UTF8.GetBytes(secretKey);

        var firstPass = AesEncryptCbcBase64(Encoding.UTF8.GetBytes(jsonPayload), PresetKey, Iv);
        var paramsValue = AesEncryptCbcBase64(Encoding.UTF8.GetBytes(firstPass), secretKeyBytes, Iv);

        var reversedKey = new string(secretKey.Reverse().ToArray());
        var encSecKey = RsaEncryptNoPadding(Encoding.UTF8.GetBytes(reversedKey));

        return new Dictionary<string, string>
        {
            ["params"] = paramsValue,
            ["encSecKey"] = encSecKey
        };
    }

    public static Dictionary<string, string> EncryptEApi(string apiPath, string jsonPayload)
    {
        var message = $"nobody{apiPath}use{jsonPayload}md5forencrypt";
        var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(message))).ToLowerInvariant();
        var data = $"{apiPath}-36cd479b6b5-{jsonPayload}-36cd479b6b5-{digest}";
        var encrypted = AesEncryptEcbHex(Encoding.UTF8.GetBytes(data), EapiKey);

        return new Dictionary<string, string>
        {
            ["params"] = encrypted
        };
    }

    private static string GenerateRandomBase62(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = Base62Chars[bytes[i] % Base62Chars.Length];
        }
        return new string(chars);
    }

    private static string AesEncryptCbcBase64(byte[] data, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var encryptor = aes.CreateEncryptor();
        var encrypted = encryptor.TransformFinalBlock(data, 0, data.Length);
        return Convert.ToBase64String(encrypted);
    }

    private static string AesEncryptEcbHex(byte[] data, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;

        using var encryptor = aes.CreateEncryptor();
        var encrypted = encryptor.TransformFinalBlock(data, 0, data.Length);
        return Convert.ToHexString(encrypted);
    }

    private static string RsaEncryptNoPadding(byte[] input)
    {
        var m = new BigInteger(input, isUnsigned: true, isBigEndian: true);
        var e = new BigInteger(Convert.FromHexString(RsaPublicKeyHex), isUnsigned: true, isBigEndian: true);
        var n = new BigInteger(Convert.FromHexString(RsaModulusHex), isUnsigned: true, isBigEndian: true);

        var result = BigInteger.ModPow(m, e, n);
        var hex = Convert.ToHexString(result.ToByteArray(isUnsigned: true, isBigEndian: true)).ToLowerInvariant();
        return hex.PadLeft(256, '0');
    }
}
