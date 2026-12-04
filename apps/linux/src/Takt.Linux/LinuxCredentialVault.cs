using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Takt.Core.Sync;

internal sealed class LinuxCredentialVault(string deviceId, string appId) : ICredentialVault
{
    private const string Secret = "libsecret-1.so.0";
    private const string Glib = "libglib-2.0.so.0";

    public string Seal(string scope, string plaintext)
    {
        string account = Account(scope);
        byte[] key = Convert.FromBase64String(FindKey(account) ?? CreateKey(account));
        byte[] token = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            byte[] payload = new byte[12 + 16 + token.Length];
            RandomNumberGenerator.Fill(payload.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(payload.AsSpan(0, 12), token, payload.AsSpan(28), payload.AsSpan(12, 16), Encoding.UTF8.GetBytes(account));
            return Convert.ToBase64String(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(token);
        }
    }

    public string Open(string scope, string ciphertext)
    {
        string account = Account(scope);
        byte[] payload = Convert.FromBase64String(ciphertext);
        if (payload.Length <= 28) throw new CryptographicException("Invalid session payload.");
        byte[] key = Convert.FromBase64String(FindKey(account) ?? throw new ApiException(401, "sign_in_required"));
        byte[] token = new byte[payload.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(payload.AsSpan(0, 12), payload.AsSpan(28), payload.AsSpan(12, 16), token, Encoding.UTF8.GetBytes(account));
            return Encoding.UTF8.GetString(token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(token);
        }
    }

    private string CreateKey(string account)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try { return StoreKey(account, Convert.ToBase64String(key)); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private string StoreKey(string account, string key) =>
        WithAttributes(account, (attributes, cancellation) =>
        {
            int stored = secret_password_storev_sync(0, attributes, null, "Takt — ключ синхронизации", key, cancellation, out nint error);
            CheckError(error);
            if (stored == 0) throw KeyringUnavailable();
            return key;
        });

    private string? FindKey(string account) =>
        WithAttributes(account, (attributes, cancellation) =>
        {
            nint password = secret_password_lookupv_sync(0, attributes, cancellation, out nint error);
            try
            {
                CheckError(error);
                return Marshal.PtrToStringUTF8(password);
            }
            finally { if (password != 0) secret_password_free(password); }
        });

    public void Forget(string scope) => WithAttributes(Account(scope), (attributes, cancellation) =>
    {
        int removed = secret_password_clearv_sync(0, attributes, cancellation, out nint error);
        CheckError(error);
        return removed;
    });

    private string Account(string scope) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId + "\n" + scope)));

    private T WithAttributes<T>(string key, Func<nint, nint, T> operation)
    {
        nint library = NativeLibrary.Load(Glib);
        nint attributes = g_hash_table_new_full(NativeLibrary.GetExport(library, "g_str_hash"),
            NativeLibrary.GetExport(library, "g_str_equal"), NativeLibrary.GetExport(library, "g_free"), NativeLibrary.GetExport(library, "g_free"));
        nint cancellable = g_cancellable_new();
        try
        {
            g_hash_table_insert(attributes, g_strdup("application"), g_strdup(appId));
            g_hash_table_insert(attributes, g_strdup("takt-session"), g_strdup(key));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var registration = timeout.Token.Register(() => g_cancellable_cancel(cancellable));
            return operation(attributes, cancellable);
        }
        finally
        {
            g_object_unref(cancellable);
            g_hash_table_unref(attributes);
            NativeLibrary.Free(library);
        }
    }

    private static void CheckError(nint error)
    {
        if (error == 0) return;
        g_error_free(error);
        throw KeyringUnavailable();
    }

    private static InvalidOperationException KeyringUnavailable() =>
        new("Не удалось открыть хранилище ключей. Разблокируйте его и повторите попытку.");

    [DllImport(Secret)] private static extern int secret_password_storev_sync(nint schema, nint attributes,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? collection, [MarshalAs(UnmanagedType.LPUTF8Str)] string label,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string password, nint cancellable, out nint error);
    [DllImport(Secret)] private static extern nint secret_password_lookupv_sync(nint schema, nint attributes, nint cancellable, out nint error);
    [DllImport(Secret)] private static extern int secret_password_clearv_sync(nint schema, nint attributes, nint cancellable, out nint error);
    [DllImport(Secret)] private static extern void secret_password_free(nint password);
    [DllImport(Glib)] private static extern nint g_hash_table_new_full(nint hash, nint equal, nint freeKey, nint freeValue);
    [DllImport(Glib)] private static extern int g_hash_table_insert(nint table, nint key, nint value);
    [DllImport(Glib)] private static extern nint g_strdup([MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Glib)] private static extern void g_hash_table_unref(nint table);
    [DllImport(Glib)] private static extern void g_error_free(nint error);
    [DllImport("libgio-2.0.so.0")] private static extern nint g_cancellable_new();
    [DllImport("libgio-2.0.so.0")] private static extern void g_cancellable_cancel(nint cancellable);
    [DllImport("libgobject-2.0.so.0")] private static extern void g_object_unref(nint instance);
}
