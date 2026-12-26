using System.Buffers;
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace BoostSSH.Protection;

/// <summary>libsecret's non-variadic API, using the desktop's persistent default collection.</summary>
internal sealed unsafe partial class SecretService : IKeyring
{
    public void Store(Guid id, ReadOnlySpan<byte> key)
    {
        Span<byte> text = stackalloc byte[Base64.GetMaxEncodedToUtf8Length(key.Length) + 1];
        try
        {
            Base64.EncodeToUtf8(key, text, out _, out int size);
            text[size] = 0;
            fixed (byte* password = text) Exchange(id, password, default);
        }
        finally { CryptographicOperations.ZeroMemory(text); }
    }

    public void Read(Guid id, Span<byte> key) => Exchange(id, null, key);

    private static void Exchange(Guid id, byte* password, Span<byte> key)
    {
        try
        {
            // The hash table borrows both UTF-8 buffers only for this synchronous call.
            Span<byte> selector = stackalloc byte[33];
            id.TryFormat(selector, out _, "N");
            selector[32] = 0;
            fixed (byte* field = "boostssh-profile\0"u8)
            fixed (byte* value = selector)
            fixed (byte* label = "BoostSSH profile key\0"u8)
            {
                nint attributes = g_hash_table_new(0, 0);
                nint cancel = g_cancellable_new();
                try
                {
                    g_hash_table_insert(attributes, field, value);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    using var registration = timeout.Token.Register(() => g_cancellable_cancel(cancel));
                    if (password != null)
                    {
                        if (secret_password_storev_sync(0, attributes, 0, label, password, cancel, 0) == 0)
                            throw new ProfileKeyException();
                        return;
                    }
                    byte* found = secret_password_lookupv_sync(0, attributes, cancel, 0);
                    if (found == null) throw new ProfileKeyException();
                    try
                    {
                        var source = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(found);
                        if (Base64.DecodeFromUtf8(source, key, out _, out int written) != OperationStatus.Done ||
                            written != key.Length) throw new ProfileKeyException();
                    }
                    finally { secret_password_free(found); }
                }
                finally
                {
                    g_object_unref(cancel);
                    g_hash_table_unref(attributes);
                }
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new ProfileKeyException(error);
        }
    }

    private const string Secret = "libsecret-1.so.0", Glib = "libglib-2.0.so.0", Gio = "libgio-2.0.so.0";

    [LibraryImport(Secret)] private static partial byte* secret_password_lookupv_sync(nint schema, nint attrs, nint cancel, nint error);
    [LibraryImport(Secret)] private static partial int secret_password_storev_sync(nint schema, nint attrs, nint collection,
        byte* label, byte* password, nint cancel, nint error);
    [LibraryImport(Secret)] private static partial void secret_password_free(byte* password);
    [LibraryImport(Glib)] private static partial nint g_hash_table_new(nint hash, nint equal);
    [LibraryImport(Glib)] private static partial int g_hash_table_insert(nint table, byte* key, byte* value);
    [LibraryImport(Glib)] private static partial void g_hash_table_unref(nint table);
    [LibraryImport(Gio)] private static partial nint g_cancellable_new();
    [LibraryImport(Gio)] private static partial void g_cancellable_cancel(nint cancel);
    [LibraryImport("libgobject-2.0.so.0")] private static partial void g_object_unref(nint obj);
}
