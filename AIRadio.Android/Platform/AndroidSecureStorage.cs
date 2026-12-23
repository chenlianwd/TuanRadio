using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Android.Util;
using AIRadio.Desktop.Services;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android 安全凭据存储实现（AndroidKeyStore AES-256-GCM 加密 + 应用私有 SharedPreferences）。
/// 所有 API Key 与音源凭据仅以密文落盘，绝不写入明文配置或日志。
/// </summary>
public sealed class AndroidSecureStorage : ISecureStorage, ICredentialCleanup
{
    private const string KeyStoreProvider = "AndroidKeyStore";
    private const string KeyAlias = "fm.tuanradio.android.credentials.v1";
    private const string PrefsName = "tuanradio_secure_creds_v1";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int GcmTagLengthBits = 128;

    private readonly ISharedPreferences _prefs;
    private readonly object _gate = new();

    public AndroidSecureStorage(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var appContext = context.ApplicationContext ?? context;
        _prefs = appContext.GetSharedPreferences(PrefsName, FileCreationMode.Private)
            ?? throw new InvalidOperationException("Android SharedPreferences is unavailable.");
    }

    public Task SaveApiKeyAsync(string service, string apiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        ArgumentNullException.ThrowIfNull(apiKey);

        lock (_gate)
        {
            var encrypted = Encrypt(apiKey);
            using var editor = _prefs.Edit();
            editor?.PutString(service, encrypted);
            editor?.Apply();
        }

        return Task.CompletedTask;
    }

    public Task<string?> GetApiKeyAsync(string service)
    {
        if (string.IsNullOrWhiteSpace(service))
            return Task.FromResult<string?>(null);

        lock (_gate)
        {
            var payload = _prefs.GetString(service, null);
            if (string.IsNullOrEmpty(payload))
                return Task.FromResult<string?>(null);

            try
            {
                return Task.FromResult<string?>(Decrypt(payload));
            }
            catch (Exception ex)
            {
                Log.Warn("TuanRadioAndroid", $"Failed to decrypt credential slot '{service}': {ex.GetType().Name}");
                return Task.FromResult<string?>(null);
            }
        }
    }

    public bool TryDeleteCredentials(params string[] services)
    {
        lock (_gate)
        {
            using var editor = _prefs.Edit();
            if (editor is null) return false;
            foreach (var service in services)
                editor.Remove(service);
            return editor.Commit();
        }
    }

    public void DeleteApiKey(string service)
    {
        if (string.IsNullOrWhiteSpace(service))
            return;

        lock (_gate)
        {
            using var editor = _prefs.Edit();
            editor?.Remove(service);
            editor?.Apply();
        }
    }

    private static IKey GetOrCreateSecretKey()
    {
        using var keyStore = KeyStore.GetInstance(KeyStoreProvider)
            ?? throw new InvalidOperationException("AndroidKeyStore is unavailable.");
        keyStore.Load(null);

        // .NET Android 绑定中 KeyStore.GetKey 返回的是 Java.Security.IKey 包装对象（IKeyInvoker），
        // 不能用 C# `is ISecretKey` 判断——否则在真机上恒为 false，会导致每次读取凭据都误新建密钥覆盖旧密钥。
        // Cipher.Init 本身接收 IKey，直接按 IKey 复用即可。
        if (keyStore.ContainsAlias(KeyAlias))
        {
            var existing = keyStore.GetKey(KeyAlias, null);
            if (existing is not null)
                return existing;
            Log.Warn("TuanRadioAndroid", "AndroidKeyStore alias exists but GetKey returned null; regenerating key.");
        }

        using var keyGenerator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeyStoreProvider)
            ?? throw new InvalidOperationException("AES KeyGenerator is unavailable.");
        using var specBuilder = new KeyGenParameterSpec.Builder(
            KeyAlias,
            KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        specBuilder.SetBlockModes(KeyProperties.BlockModeGcm);
        specBuilder.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone);
        specBuilder.SetKeySize(256);
        using var spec = specBuilder.Build();
        keyGenerator.Init(spec);
        return keyGenerator.GenerateKey()
            ?? throw new InvalidOperationException("Failed to generate AndroidKeyStore secret key.");
    }

    private static string Encrypt(string plaintext)
    {
        using var key = GetOrCreateSecretKey();
        using var cipher = Cipher.GetInstance(Transformation)
            ?? throw new InvalidOperationException("AES/GCM cipher is unavailable.");
        cipher.Init(CipherMode.EncryptMode, key);
        var iv = cipher.GetIV() ?? throw new InvalidOperationException("Cipher did not generate IV.");
        var cipherBytes = cipher.DoFinal(Encoding.UTF8.GetBytes(plaintext))
            ?? throw new InvalidOperationException("Encryption returned null.");

        var combined = new byte[1 + iv.Length + cipherBytes.Length];
        combined[0] = (byte)iv.Length;
        Buffer.BlockCopy(iv, 0, combined, 1, iv.Length);
        Buffer.BlockCopy(cipherBytes, 0, combined, 1 + iv.Length, cipherBytes.Length);
        return Convert.ToBase64String(combined);
    }

    private static string Decrypt(string encoded)
    {
        var combined = Convert.FromBase64String(encoded);
        if (combined.Length < 14)
            throw new InvalidOperationException("Corrupted credential payload.");

        var ivLen = combined[0];
        if (ivLen <= 0 || combined.Length <= 1 + ivLen)
            throw new InvalidOperationException("Invalid IV length in credential payload.");

        var iv = new byte[ivLen];
        var cipherBytes = new byte[combined.Length - 1 - ivLen];
        Buffer.BlockCopy(combined, 1, iv, 0, ivLen);
        Buffer.BlockCopy(combined, 1 + ivLen, cipherBytes, 0, cipherBytes.Length);

        using var key = GetOrCreateSecretKey();
        using var cipher = Cipher.GetInstance(Transformation)
            ?? throw new InvalidOperationException("AES/GCM cipher is unavailable.");
        using var spec = new GCMParameterSpec(GcmTagLengthBits, iv);
        cipher.Init(CipherMode.DecryptMode, key, spec);
        var plainBytes = cipher.DoFinal(cipherBytes)
            ?? throw new InvalidOperationException("Decryption returned null.");
        return Encoding.UTF8.GetString(plainBytes);
    }
}
