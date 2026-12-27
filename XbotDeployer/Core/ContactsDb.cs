using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;

namespace XbotDeployer.Core;

public record ContactItem(long Id, string Username, string Password, string Remark, string CreatedAt, string? LastUsedAt)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Remark) ? Username : $"{Remark} ({Username})";
}

public sealed class ContactsDb
{
    private static readonly byte[] LegacyXorKey = Encoding.UTF8.GetBytes("xbot_deployer_local_key");
    private readonly string _dbPath;

    public ContactsDb(string? dbPath = null)
    {
        _dbPath = dbPath ?? ResolveDefaultDbPath();
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        InitDb();
    }

    private static string ResolveDefaultDbPath()
    {
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XbotDeployer");
        var appDataDb = Path.Combine(appData, "contacts.db");
        if (File.Exists(appDataDb)) return appDataDb;

        var legacyDb = Path.Combine(AppContext.BaseDirectory, "contacts.db");
        Directory.CreateDirectory(appData);
        if (File.Exists(legacyDb))
        {
            try
            {
                File.Move(legacyDb, appDataDb);
                return appDataDb;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 目录只读或旧进程占用导致 Move 失败时，回退到先写临时文件再原子替换；
                // 若连复制也失败，则继续使用旧库路径，绝不新建空白库遮蔽既有联系人。
                var tempCopy = appDataDb + ".migrating." + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(legacyDb, tempCopy, overwrite: true);
                    File.Move(tempCopy, appDataDb, overwrite: false);
                    try { File.Delete(legacyDb); } catch { }
                    return appDataDb;
                }
                catch
                {
                    try { if (File.Exists(tempCopy)) File.Delete(tempCopy); } catch { }
                    return File.Exists(appDataDb) ? appDataDb : legacyDb;
                }
            }
        }

        return appDataDb;
    }

    internal static string EncryptPassword(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return plainText;
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var cipher = CommonUtil.ProtectCurrentUser(bytes);
        return "dpapi:" + Convert.ToBase64String(cipher);
    }

    internal static string DecryptPassword(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return stored;

        if (stored.StartsWith("dpapi:", StringComparison.Ordinal))
        {
            try
            {
                var raw = Convert.FromBase64String(stored[6..]);
                var plain = CommonUtil.UnprotectCurrentUser(raw);
                return Encoding.UTF8.GetString(plain);
            }
            catch
            {
                return "";
            }
        }

        if (stored.StartsWith("xbot:", StringComparison.Ordinal))
        {
            try
            {
                var raw = Convert.FromBase64String(stored[5..]);
                for (var i = 0; i < raw.Length; i++)
                {
                    raw[i] = (byte)(raw[i] ^ LegacyXorKey[i % LegacyXorKey.Length]);
                }
                return Encoding.UTF8.GetString(raw);
            }
            catch
            {
                return stored;
            }
        }

        return stored;
    }

    private SqliteConnection OpenConnection()
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            DefaultTimeout = 5
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitDb()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS user (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                username TEXT UNIQUE NOT NULL,
                password TEXT NOT NULL,
                remark TEXT,
                created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
                last_used_at TIMESTAMP
            );";
        cmd.ExecuteNonQuery();
    }

    public List<ContactItem> GetAll()
    {
        var list = new List<ContactItem>();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, username, password, remark, created_at, last_used_at FROM user ORDER BY id DESC";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            var user = reader.GetString(1);
            var pwd = DecryptPassword(reader.GetString(2));
            var remark = reader.IsDBNull(3) ? "" : reader.GetString(3);
            var created = reader.IsDBNull(4) ? "" : reader.GetString(4);
            var lastUsed = reader.IsDBNull(5) ? null : reader.GetString(5);
            list.Add(new ContactItem(id, user, pwd, remark, created, lastUsed));
        }
        return list;
    }

    public bool AddOrUpdate(string username, string password, string remark = "", bool preserveExistingRemark = false)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return false;

        // 保留密码原样（不做 Trim），与 AuthService.LoginShadowBotAsync 保持一致
        var encPassword = EncryptPassword(password);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = preserveExistingRemark
            ? @"
                INSERT INTO user (username, password, remark, last_used_at)
                VALUES ($u, $p, $r, CURRENT_TIMESTAMP)
                ON CONFLICT(username) DO UPDATE SET
                    password = excluded.password,
                    remark = CASE WHEN TRIM(COALESCE(user.remark, '')) <> '' THEN user.remark ELSE excluded.remark END,
                    last_used_at = CURRENT_TIMESTAMP;"
            : @"
                INSERT INTO user (username, password, remark, last_used_at)
                VALUES ($u, $p, $r, CURRENT_TIMESTAMP)
                ON CONFLICT(username) DO UPDATE SET
                    password = excluded.password,
                    remark = excluded.remark,
                    last_used_at = CURRENT_TIMESTAMP;";
        cmd.Parameters.AddWithValue("$u", username.Trim());
        cmd.Parameters.AddWithValue("$p", encPassword);
        cmd.Parameters.AddWithValue("$r", (remark ?? "").Trim());
        cmd.ExecuteNonQuery();
        return true;
    }

    public bool Delete(string username)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM user WHERE username = $u";
        cmd.Parameters.AddWithValue("$u", username.Trim());
        return cmd.ExecuteNonQuery() > 0;
    }

    public ContactItem? GetByUsername(string username)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, username, password, remark, created_at, last_used_at FROM user WHERE username = $u";
        cmd.Parameters.AddWithValue("$u", username.Trim());
        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            var id = reader.GetInt64(0);
            var user = reader.GetString(1);
            var pwd = DecryptPassword(reader.GetString(2));
            var remark = reader.IsDBNull(3) ? "" : reader.GetString(3);
            var created = reader.IsDBNull(4) ? "" : reader.GetString(4);
            var lastUsed = reader.IsDBNull(5) ? null : reader.GetString(5);
            return new ContactItem(id, user, pwd, remark, created, lastUsed);
        }
        return null;
    }
}
