using System.Security.Cryptography;
using KeyNest.Core.Models;
using KeyNest.Core.Security;

namespace KeyNest.Core.Storage;

/// <summary>本体は新しいパスワードで保存済みだが、バックアップの更新が完了しなかった。</summary>
public sealed class BackupUpdateException(Exception inner)
    : IOException("バックアップを更新できませんでした。", inner);

/// <summary>
/// ロック解除中の保存ファイル。平文の <see cref="Vault"/> と鍵を保持し、保存を担当する。
/// </summary>
public sealed class VaultSession : IDisposable
{
    private VaultKey _key;
    private byte[]? _savedHash;

    public string FilePath { get; }
    public Vault Vault { get; }

    /// <summary>.bak が古いパスワードで開ける可能性がある。次に保存できれば解消する。</summary>
    public bool BackupUpdatePending { get; private set; }

    private VaultSession(string filePath, Vault vault, VaultKey key)
    {
        FilePath = filePath;
        Vault = vault;
        _key = key;
    }

    public static VaultSession Create(string filePath, string masterPassword, Vault? vault = null)
    {
        if (File.Exists(filePath))
            throw new IOException($"ファイルが既に存在します: {filePath}");

        var session = new VaultSession(filePath, vault ?? Vault.CreateDefault(), VaultKey.CreateNew(masterPassword));
        try
        {
            session.Save();
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public static VaultSession Open(string filePath, string masterPassword)
    {
        var data = File.ReadAllBytes(filePath);
        var header = VaultCrypto.ReadHeader(data);
        return Open(filePath, data, VaultKey.Derive(masterPassword, header.Salt, header.Iterations));
    }

    /// <summary>
    /// 生の鍵で開く（Windows Hello でのロック解除）。マスターパスワードが変更されていると
    /// ソルトが変わっているため <see cref="InvalidPasswordException"/> になる。
    /// </summary>
    public static VaultSession OpenWithKey(string filePath, ReadOnlySpan<byte> rawKey)
    {
        var data = File.ReadAllBytes(filePath);
        var header = VaultCrypto.ReadHeader(data);
        return Open(filePath, data, VaultKey.FromRawKey(rawKey, header.Salt, header.Iterations));
    }

    private static VaultSession Open(string filePath, byte[] data, VaultKey key)
    {
        try
        {
            var plaintext = VaultCrypto.Decrypt(data, key);
            return new VaultSession(filePath, VaultSerializer.Deserialize(plaintext), key)
            {
                _savedHash = SHA256.HashData(data),
            };
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 一時ファイルに書いてから置き換える。既存ファイルは .bak として1世代残す。
    /// </summary>
    public void Save()
    {
        var plaintext = VaultSerializer.Serialize(Vault);
        var encrypted = VaultCrypto.Encrypt(plaintext, _key);

        var dir = Path.GetDirectoryName(Path.GetFullPath(FilePath))!;
        Directory.CreateDirectory(dir);
        // 別プロセスとの照合から置換までを排他する。停電などで残ったロックファイルは、開いているプロセスが無ければ再利用する。
        using var saveLock = new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        // 保存ファイルが削除・移動されていたら作り直す。新規作成時（ハッシュなし）は既存のファイルを上書きしない。
        var replaceExisting = _savedHash is not null && File.Exists(FilePath);
        if (replaceExisting)
        {
            using var current = File.OpenRead(FilePath);
            if (!SHA256.HashData(current).AsSpan().SequenceEqual(_savedHash))
                throw new IOException("別の操作で保存ファイルが変更されたため、上書きを中止しました。");
        }
        var tempPath = Path.Combine(dir, Path.GetRandomFileName());
        var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (fs)
            {
                fs.Write(encrypted);
                fs.Flush(flushToDisk: true);
            }
            if (replaceExisting)
                File.Replace(tempPath, FilePath, FilePath + ".bak");
            else
                File.Move(tempPath, FilePath);
        }
        catch
        {
            File.Delete(tempPath);
            throw;
        }
        _savedHash = SHA256.HashData(encrypted);
        BackupUpdatePending = false;
    }

    /// <summary>
    /// ロック解除中のまま本人確認する（トレイからの復元時など）。ファイルは読み直さず、保持している鍵と比較する。
    /// </summary>
    public bool VerifyPassword(string password)
    {
        using var candidate = VaultKey.Derive(password, _key.Salt, _key.Iterations);
        return candidate.Matches(_key);
    }

    /// <summary>Windows Hello 登録用に、いまの鍵のコピーを返す。使い終わったら消去すること。</summary>
    public byte[] ExportKey() => _key.ExportKeyBytes();

    /// <summary>
    /// 新しいマスターパスワードで保存し直す（未保存の変更も含む）。保存に失敗したら元の鍵に戻す。
    /// </summary>
    public void ChangeMasterPassword(string newPassword)
    {
        var oldKey = _key;
        _key = VaultKey.CreateNew(newPassword);
        try
        {
            Save();
        }
        catch
        {
            _key.Dispose();
            _key = oldKey;
            throw;
        }
        oldKey.Dispose();
        // .bak は直前のファイル（古いパスワードで開ける）になるので、もう一度保存して新しいパスワードのものに置き換える。
        // パスワードが漏れた可能性があって変更する場合に、古いパスワードでデータを開けるファイルを残さないため。
        try
        {
            Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BackupUpdatePending = true;
            throw new BackupUpdateException(ex);
        }
    }

    public void Dispose() => _key.Dispose();
}
