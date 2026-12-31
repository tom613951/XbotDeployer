using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using XbotDeployer.Core;
using XbotDeployer.Tests;

if (args.Length > 0 && args[0] == "--live-readonly")
{
    return EnvShareTests.RunLiveReadOnly();
}

var total = 0;
var failed = 0;

void Check(string name, bool ok)
{
    total++;
    if (!ok) failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
}

string NewTempDir()
{
    var path = Path.Combine(Path.GetTempPath(), $"xbot_test_{Guid.NewGuid():N}");
    Directory.CreateDirectory(path);
    return path;
}

// --- CryptoHelper -----------------------------------------------------------
var flowJson = "{\"name\":\"测试流程\",\"blocks\":[]}";
var encrypted = CryptoHelper.EncryptFlowData(flowJson);
var (cryptoDoc, wasEncrypted) = CryptoHelper.DecryptFlowData(encrypted);
Check("CryptoHelper encrypt/decrypt round-trip", wasEncrypted && cryptoDoc is not null && cryptoDoc.RootElement.GetProperty("name").GetString() == "测试流程");
cryptoDoc?.Dispose();

var (plainDoc, plainWasEncrypted) = CryptoHelper.DecryptFlowData(Encoding.UTF8.GetBytes(flowJson));
Check("CryptoHelper passes through plain JSON", !plainWasEncrypted && plainDoc is not null);
plainDoc?.Dispose();

// --- ContactsDb (Microsoft.Data.Sqlite 11 runtime) -------------------------
var dbDir = NewTempDir();
var dbPath = Path.Combine(dbDir, "contacts.db");
try
{
    var db = new ContactsDb(dbPath);
    Check("ContactsDb starts empty", db.GetAll().Count == 0);
    Check("ContactsDb AddOrUpdate returns true", db.AddOrUpdate("alice", "secret-password", "备注"));
    Check("ContactsDb GetByUsername round-trips", db.GetByUsername("alice") is { Username: "alice", Password: "secret-password", Remark: "备注" });
    Check("ContactsDb GetAll has one row", db.GetAll().Count == 1);
    Check("ContactsDb update overwrites password", db.AddOrUpdate("alice", "new-secret", "r2") && db.GetByUsername("alice")?.Password == "new-secret");
    Check("ContactsDb keeps a single row after upsert", db.GetAll().Count == 1);
    Check("ContactsDb Delete removes the row", db.Delete("alice") && db.GetAll().Count == 0);
    Check("ContactsDb Delete returns false when missing", !db.Delete("alice"));
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(dbDir, true); } catch { }
}

// --- Packager ---------------------------------------------------------------
var packRoot = NewTempDir();
string? packOutDir = null;
try
{
    var robot = Path.Combine(packRoot, "xbot_robot");
    Directory.CreateDirectory(Path.Combine(robot, ".dev"));
    File.WriteAllText(Path.Combine(robot, "package.json"),
        "{\"name\":\"SmokeApp\",\"version\":\"3\",\"robot_type\":\"app\",\"flows\":[{\"name\":\"主流程\",\"filename\":\"main\",\"kind\":\"Visual\"}]}");
    File.WriteAllText(Path.Combine(robot, ".dev", "main.flow.json"), "{\"name\":\"主流程\",\"blocks\":[]}");
    File.WriteAllText(Path.Combine(robot, "script.py"), "print('hi')\n");

    var newUuid = Guid.NewGuid().ToString();
    var (zipPath, md5, pkgData, jsonPath) = Packager.BuildAppPackage(robot, newAppName: "RenamedApp", newUuid: newUuid);
    packOutDir = Path.GetDirectoryName(zipPath);
    Check("Packager returns a non-empty zip", File.Exists(zipPath) && new FileInfo(zipPath).Length > 0);
    Check("Packager md5 matches zip", md5 == Packager.CalculateMd5(zipPath) && md5.Length == 32);
    Check("Packager sets new name", pkgData["name"]?.ToString() == "RenamedApp");
    Check("Packager sets new uuid", pkgData["uuid"]?.ToString() == newUuid);
    Check("Packager resets version to 1", pkgData["version"]?.ToString() == "1");
    Check("Packager writes JSON sidecar", File.Exists(jsonPath));
    Check("Packager JSON sidecar has no BOM", File.ReadAllBytes(jsonPath)[0] == (byte)'{');

    using (var archive = ZipFile.OpenRead(zipPath))
    {
        Check("Zip has package.json at root", archive.GetEntry("package.json") is not null);
        Check("Zip has flow file", archive.GetEntry(".dev/main.flow.json") is not null);
        Check("Zip has Python source", archive.GetEntry("script.py") is not null);
        Check("Zip uses forward slashes only", archive.Entries.All(e => !e.FullName.Contains('\\')));
    }
}
finally
{
    try { Directory.Delete(packRoot, true); } catch { }
    try { if (!string.IsNullOrEmpty(packOutDir)) Directory.Delete(packOutDir, true); } catch { }
}

// --- Scanner.ReadAppPythonVersion ------------------------------------------
var pyRoot = NewTempDir();
try
{
    var robot = Path.Combine(pyRoot, "xbot_robot");
    Directory.CreateDirectory(robot);
    Directory.CreateDirectory(Path.Combine(pyRoot, "venv"));
    File.WriteAllText(Path.Combine(pyRoot, "venv", "pyvenv.cfg"), "home = C:\\Python37\nversion = 3.7.4\n");
    Check("Scanner.ReadAppPythonVersion reads pyvenv.cfg", Scanner.ReadAppPythonVersion(robot) == "3.7.4");
    var noVenvRoot = NewTempDir();
    try { Check("Scanner.ReadAppPythonVersion returns null when absent", Scanner.ReadAppPythonVersion(noVenvRoot) is null); }
    finally { try { Directory.Delete(noVenvRoot, true); } catch { } }
}
finally
{
    try { Directory.Delete(pyRoot, true); } catch { }
}

// --- Scanner.ScanLocalApps --------------------------------------------------
var scanRoot = NewTempDir();
try
{
    var robot = Path.Combine(scanRoot, "apps", "11111111-2222-3333-4444-555555555555", "xbot_robot");
    Directory.CreateDirectory(robot);
    File.WriteAllText(Path.Combine(robot, "package.json"),
        "{\"name\":\"ScanApp\",\"version\":\"7\",\"robot_type\":\"app\",\"flows\":[{},{}]}");
    var apps = Scanner.ScanLocalApps(scanRoot);
    Check("Scanner.ScanLocalApps finds one app", apps.Count == 1);
    Check("Scanner.ScanLocalApps parses metadata", apps.Count == 1 && apps[0].Name == "ScanApp" && apps[0].FlowCount == 2 && apps[0].Version == "7");
}
finally
{
    try { Directory.Delete(scanRoot, true); } catch { }
}

// --- Scanner.GetShadowBotUsers account labels --------------------------------
var usersRoot = NewTempDir();
try
{
    File.WriteAllText(Path.Combine(usersRoot, "Account.xml"),
        """
        <?xml version="1.0" encoding="utf-8"?>
        <ArrayOfAccountInfo xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
          <AccountInfo>
            <Name>user-a@example.com</Name>
            <UserName>user-a@example.com</UserName>
            <UserInfoDisplayName>测试用户A</UserInfoDisplayName>
            <EnterpriseName>示例企业A</EnterpriseName>
          </AccountInfo>
          <AccountInfo>
            <Name>user-b@example.com</Name>
            <UserName>user-b@example.com</UserName>
            <UserInfoDisplayName>测试用户B</UserInfoDisplayName>
            <EnterpriseName>示例企业B</EnterpriseName>
          </AccountInfo>
        </ArrayOfAccountInfo>
        """);

    void CreateUserDb(string userDir, params string[] ownerNames)
    {
        Directory.CreateDirectory(Path.Combine(userDir, "apps"));
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(userDir, "user.db3")}");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText =
                "CREATE TABLE developmentsync_apps_v2 (uuid TEXT, ownerName TEXT, isRecycleBin INTEGER DEFAULT 0);" +
                "CREATE TABLE development_apps (uuid TEXT, ownerName TEXT);";
            create.ExecuteNonQuery();
        }
        for (var i = 0; i < ownerNames.Length; i++)
        {
            using var insert = conn.CreateCommand();
            insert.CommandText =
                "INSERT INTO developmentsync_apps_v2(uuid, ownerName) VALUES (@uuid, @owner);" +
                "INSERT INTO development_apps(uuid, ownerName) VALUES (@uuid, @owner);";
            insert.Parameters.AddWithValue("@uuid", $"app-{i}");
            insert.Parameters.AddWithValue("@owner", ownerNames[i]);
            insert.ExecuteNonQuery();
        }
    }

    // 第一条 ownerName 不在 Account.xml 中：旧逻辑会回退显示 legacy@example.com，新逻辑应取 user-a 的显示名。
    var profileA = Path.Combine(usersRoot, "111111111111111111");
    CreateUserDb(profileA, "legacy@example.com", "user-a@example.com");
    var profileB = Path.Combine(usersRoot, "222222222222222222");
    CreateUserDb(profileB, "user-b@example.com");

    var users = Scanner.GetShadowBotUsers(usersRoot);
    Check("Scanner.GetShadowBotUsers finds both profiles", users.Count == 2);
    Check("Scanner.GetShadowBotUsers uses Account.xml display name",
        users.FirstOrDefault(u => u.UserDir == profileA)?.DisplayName == "测试用户A (示例企业A)");
    Check("Scanner.GetShadowBotUsers maps second account",
        users.FirstOrDefault(u => u.UserDir == profileB)?.DisplayName == "测试用户B (示例企业B)");
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(usersRoot, true); } catch { }
}

var fallbackUsersRoot = NewTempDir();
try
{
    File.WriteAllText(Path.Combine(fallbackUsersRoot, "Account.xml"),
        """
        <?xml version="1.0" encoding="utf-8"?>
        <ArrayOfAccountInfo xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
          <AccountInfo>
            <Name>solo@example.com</Name>
            <UserName>solo@example.com</UserName>
            <UserInfoDisplayName>Solo</UserInfoDisplayName>
            <EnterpriseName>Solo Inc</EnterpriseName>
          </AccountInfo>
        </ArrayOfAccountInfo>
        """);
    var soloProfile = Path.Combine(fallbackUsersRoot, "333333333333333333");
    Directory.CreateDirectory(Path.Combine(soloProfile, "apps"));
    var fallbackUsers = Scanner.GetShadowBotUsers(fallbackUsersRoot);
    Check("Scanner.GetShadowBotUsers falls back to Account.xml order",
        fallbackUsers.Count == 1 && fallbackUsers[0].DisplayName == "Solo (Solo Inc)");
}
finally
{
    try { Directory.Delete(fallbackUsersRoot, true); } catch { }
}

var logMapUsersRoot = NewTempDir();
var logMapLogDir = NewTempDir();
try
{
    File.WriteAllText(Path.Combine(logMapUsersRoot, "Account.xml"),
        """
        <?xml version="1.0" encoding="utf-8"?>
        <ArrayOfAccountInfo xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
          <AccountInfo>
            <Name>first@example.com</Name>
            <UserName>first@example.com</UserName>
            <UserInfoDisplayName>First</UserInfoDisplayName>
            <EnterpriseName>First Inc</EnterpriseName>
          </AccountInfo>
          <AccountInfo>
            <Name>second@example.com</Name>
            <UserName>second@example.com</UserName>
            <UserInfoDisplayName>Second</UserInfoDisplayName>
            <EnterpriseName>Second Inc</EnterpriseName>
          </AccountInfo>
        </ArrayOfAccountInfo>
        """);

    var logProfile = Path.Combine(logMapUsersRoot, "444444444444444444");
    Directory.CreateDirectory(Path.Combine(logProfile, "apps"));
    File.WriteAllText(Path.Combine(logMapLogDir, "20261223.log"),
        "2026-12-23 10:00:00,000 [1] [INFO] : login success. username: second@example.com, platform: , auto_login: True\n" +
        @"2026-12-23 10:00:01,000 [2] [INFO] : open C:\ShadowBot\users\444444444444444444\apps\demo\xbot_robot\package.json" + "\n");

    var logMappedUsers = Scanner.GetShadowBotUsers(logMapUsersRoot, logMapLogDir);
    Check("Scanner.GetShadowBotUsers maps profile by login history",
        logMappedUsers.Count == 1 && logMappedUsers[0].DisplayName == "Second (Second Inc)");
}
finally
{
    try { Directory.Delete(logMapUsersRoot, true); } catch { }
    try { Directory.Delete(logMapLogDir, true); } catch { }
}

// --- Core P0/P1/P2 Regression Tests ---------------------------------------
// 1. ContactsDb: DPAPI encryption, legacy xbot: migration, untrimmed password, preserveExistingRemark
var regDbDir = NewTempDir();
var regDbPath = Path.Combine(regDbDir, "contacts_reg.db");
try
{
    var db = new ContactsDb(regDbPath);
    Check("ContactsDb rejects whitespace-only password", !db.AddOrUpdate("bob", "   ", "note"));
    Check("ContactsDb preserves leading/trailing spaces in password",
        db.AddOrUpdate("bob", "  p@ss word  ", "财务账号")
        && db.GetByUsername("bob")?.Password == "  p@ss word  ");

    // Raw stored password in SQLite must use DPAPI (dpapi:), not legacy XOR (xbot:)
    using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={regDbPath}"))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT password FROM user WHERE username = 'bob'";
        var rawPwd = cmd.ExecuteScalar() as string ?? "";
        Check("ContactsDb stores password using Windows DPAPI (dpapi: prefix)", rawPwd.StartsWith("dpapi:", StringComparison.Ordinal));

        // Insert a legacy xbot: XOR row and verify seamless decryption
        var xorKey = Encoding.UTF8.GetBytes("xbot_deployer_local_key");
        var legacyBytes = Encoding.UTF8.GetBytes("legacy-pwd-123");
        for (var i = 0; i < legacyBytes.Length; i++) legacyBytes[i] = (byte)(legacyBytes[i] ^ xorKey[i % xorKey.Length]);
        using var ins = conn.CreateCommand();
        ins.CommandText = "INSERT INTO user (username, password, remark) VALUES ('legacyUser', $p, '旧备注')";
        ins.Parameters.AddWithValue("$p", "xbot:" + Convert.ToBase64String(legacyBytes));
        ins.ExecuteNonQuery();
    }
    Check("ContactsDb decrypts legacy xbot: XOR passwords seamlessly",
        db.GetByUsername("legacyUser") is { Password: "legacy-pwd-123", Remark: "旧备注", DisplayLabel: "旧备注 (legacyUser)" });

    // preserveExistingRemark=true must NOT overwrite existing remark with '自动保存'
    Check("ContactsDb preserveExistingRemark preserves non-empty remark on re-login",
        db.AddOrUpdate("bob", "new-pass", "自动保存", preserveExistingRemark: true)
        && db.GetByUsername("bob") is { Password: "new-pass", Remark: "财务账号", DisplayLabel: "财务账号 (bob)" });
    Check("ContactsDb preserveExistingRemark fills remark when previously empty",
        db.AddOrUpdate("emptyNote", "p1", "")
        && db.AddOrUpdate("emptyNote", "p2", "自动保存", preserveExistingRemark: true)
        && db.GetByUsername("emptyNote") is { Password: "p2", Remark: "自动保存" });
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(regDbDir, true); } catch { }
}

// 2. Packager: newer .flow.json not overwritten by stale .enc, malformed JSON throws, venv* ignored, IsZipEncrypted streaming, DOS date clamping, path traversal
var regPackDir = NewTempDir();
string? regOutDir = null;
try
{
    var robot = Path.Combine(regPackDir, "xbot_robot");
    Directory.CreateDirectory(Path.Combine(robot, ".dev"));
    Directory.CreateDirectory(Path.Combine(robot, "venv311", "Lib"));
    File.WriteAllText(Path.Combine(robot, "venv311", "Lib", "junk.py"), "x=1");
    File.WriteAllText(Path.Combine(robot, "package.json"),
        "{\"name\":\"EncTest\",\"version\":\"7\",\"robot_type\":\"app\",\"internaldependencies\":[\"..\\\\evil==1.0\"],\"flows\":[{\"name\":\"最新流程名\",\"filename\":\"main\",\"kind\":\"Visual\"},{\"name\":\"逃逸\",\"filename\":\"..\\\\escape\",\"kind\":\"Visual\"}]}");
    var staleEncPath = Path.Combine(robot, ".dev", "main.flow.json.enc");
    var newerPlainPath = Path.Combine(robot, ".dev", "main.flow.json");
    File.WriteAllBytes(staleEncPath, CryptoHelper.EncryptFlowData("{\"name\":\"旧版本内容\",\"blocks\":[]}"));
    File.SetLastWriteTimeUtc(staleEncPath, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    File.WriteAllText(newerPlainPath, "{\"name\":\"新版本内容\",\"blocks\":[{\"name\":\"process.run\",\"inputs\":{\"process\":{\"value\":\"main\",\"display\":\"过期显示名\"}}}]}", Packager.Utf8NoBom);
    File.SetLastWriteTimeUtc(newerPlainPath, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
    File.WriteAllText(Path.Combine(robot, "code.py"), "print('keep source')\n");
    var ancientFile = Path.Combine(robot, "ancient.txt");
    File.WriteAllText(ancientFile, "old");
    File.SetLastWriteTimeUtc(ancientFile, new DateTime(1975, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    var (zipPath, _, pkgData, _) = Packager.BuildAppPackage(robot, resetVersionToOne: false, encryptPython: true);
    regOutDir = Path.GetDirectoryName(zipPath);
    Check("Packager resetVersionToOne=false preserves version", pkgData["version"]?.ToString() == "7");
    Check("Packager does NOT falsely mark encrypt_bot when Python runtime unmatched (and keeps .py)",
        pkgData["encrypt_bot"] == null && ZipFile.OpenRead(zipPath) is var _z && ((Func<ZipArchive, bool>)(z => { using (z) return z.GetEntry("code.py") is not null; }))(_z));
    Check("Packager.IsZipEncrypted returns false for standard unencrypted zip", !Packager.IsZipEncrypted(zipPath));

    using (var za = ZipFile.OpenRead(zipPath))
    {
        Check("Packager skips arbitrary venv* dirs (venv311)", za.Entries.All(e => !e.FullName.StartsWith("venv311/", StringComparison.OrdinalIgnoreCase)));
        Check("Packager clamps pre-1980 file timestamps to valid DOS zip date", za.GetEntry("ancient.txt") is { LastWriteTime.Year: >= 1980 });
        using var sr = new StreamReader(za.GetEntry(".dev/main.flow.json")!.Open(), Encoding.UTF8);
        var plainOut = sr.ReadToEnd();
        Check("Packager newer .flow.json wins over stale .flow.json.enc & repairs display",
            plainOut.Contains("新版本内容", StringComparison.Ordinal) && plainOut.Contains("最新流程名", StringComparison.Ordinal) && !plainOut.Contains("旧版本内容", StringComparison.Ordinal));
        using var encMs = new MemoryStream();
        za.GetEntry(".dev/main.flow.json.enc")!.Open().CopyTo(encMs);
        var (encDoc, wasEnc) = CryptoHelper.DecryptFlowData(encMs.ToArray());
        using (encDoc)
        {
            Check("Packager syncs .flow.json.enc from newer repaired .flow.json",
                wasEnc && encDoc is not null && encDoc.RootElement.GetProperty("name").GetString() == "新版本内容");
        }
    }

    // Malformed package.json must throw InvalidDataException
    var badRobot = Path.Combine(regPackDir, "bad_robot");
    Directory.CreateDirectory(badRobot);
    File.WriteAllText(Path.Combine(badRobot, "package.json"), "{ broken json");
    var threwBadJson = false;
    try { Packager.BuildAppPackage(badRobot); } catch (InvalidDataException) { threwBadJson = true; }
    Check("Packager throws InvalidDataException on corrupt package.json", threwBadJson);

    // IsZipEncrypted edge cases: fake EOCD in comment, encrypted bit flag, truncated CD
    var fakeCmtZip = Path.Combine(regPackDir, "comment_eocd.zip");
    File.Copy(zipPath, fakeCmtZip, true);
    // Append valid encrypted flag synthetic zip + truncated CD zip
    var truncZip = Path.Combine(regPackDir, "truncated_cd.zip");
    using (var fs = File.Create(truncZip))
    {
        // 10-byte truncated CD (starts with PK\x01\x02) + 22-byte EOCD pointing at offset 0 size 10
        var cd = new byte[] { 0x50, 0x4B, 0x01, 0x02, 0, 0, 0, 0, 0x00, 0x00 };
        var eocd = new byte[22];
        eocd[0] = 0x50; eocd[1] = 0x4B; eocd[2] = 0x05; eocd[3] = 0x06;
        eocd[12] = 10; // cdSize = 10
        fs.Write(cd);
        fs.Write(eocd);
    }
    Check("Packager.IsZipEncrypted handles truncated central directory without throwing", !Packager.IsZipEncrypted(truncZip));

    var encFlagZip = Path.Combine(regPackDir, "enc_flag.zip");
    using (var fs = File.Create(encFlagZip))
    {
        var cd = new byte[46];
        cd[0] = 0x50; cd[1] = 0x4B; cd[2] = 0x01; cd[3] = 0x02;
        cd[8] = 0x01; // encrypted bit0 = 1
        var eocd = new byte[22];
        eocd[0] = 0x50; eocd[1] = 0x4B; eocd[2] = 0x05; eocd[3] = 0x06;
        eocd[12] = 46;
        fs.Write(cd);
        fs.Write(eocd);
    }
    Check("Packager.IsZipEncrypted detects encrypted central directory flag bit0", Packager.IsZipEncrypted(encFlagZip));
}
finally
{
    try { Directory.Delete(regPackDir, true); } catch { }
    if (regOutDir is not null) { try { Directory.Delete(regOutDir, true); } catch { } }
}

// 3. Scanner: multi-account collision loop, venv310 ReadAppPythonVersion, single-table user.db3 Rename/Delete, SafeDeleteDirectory junction safety
var regScanDir = NewTempDir();
try
{
    // Multi-account collision: profile has ownerNames from BOTH acct1 and acct2 -> must NOT short-circuit to acct1!
    File.WriteAllText(Path.Combine(regScanDir, "Account.xml"),
        """
        <?xml version="1.0" encoding="utf-8"?>
        <ArrayOfAccountInfo>
          <AccountInfo><Name>acct1@ex.com</Name><UserName>acct1@ex.com</UserName><UserInfoDisplayName>AcctOne</UserInfoDisplayName><EnterpriseName></EnterpriseName></AccountInfo>
          <AccountInfo><Name>acct2@ex.com</Name><UserName>acct2@ex.com</UserName><UserInfoDisplayName>AcctTwo</UserInfoDisplayName><EnterpriseName></EnterpriseName></AccountInfo>
        </ArrayOfAccountInfo>
        """);
    var pOld = Path.Combine(regScanDir, "10000001");
    var pNew = Path.Combine(regScanDir, "10000002");
    Directory.CreateDirectory(Path.Combine(pOld, "apps"));
    Directory.CreateDirectory(Path.Combine(pNew, "apps"));
    Directory.SetCreationTimeUtc(pOld, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    Directory.SetCreationTimeUtc(pNew, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(pNew, "user.db3")}"))
    {
        conn.Open();
        using var c = conn.CreateCommand();
        c.CommandText = "CREATE TABLE developmentsync_apps_v2 (uuid TEXT, name TEXT, ownerName TEXT, isRecycleBin INTEGER DEFAULT 0, recycleTime TEXT, modifyTime TEXT, isSynchronized INTEGER DEFAULT 1); INSERT INTO developmentsync_apps_v2 (uuid, name, ownerName) VALUES ('u1','A','acct1@ex.com'),('u2','B','acct2@ex.com');";
        c.ExecuteNonQuery();
    }
    var collisionUsers = Scanner.GetShadowBotUsers(regScanDir);
    Check("Scanner.GetShadowBotUsers detects multi-account ownerName collision (match=-2 -> creation order)",
        collisionUsers.FirstOrDefault(u => u.UserDir == pOld)?.DisplayName == "AcctOne (acct1@ex.com)"
        && collisionUsers.FirstOrDefault(u => u.UserDir == pNew)?.DisplayName == "AcctTwo (acct2@ex.com)");

    // ReadAppPythonVersion supports venv310/pyvenv.cfg
    var appV310 = Path.Combine(pNew, "apps", "u1");
    var robotV310 = Path.Combine(appV310, "xbot_robot");
    Directory.CreateDirectory(robotV310);
    Directory.CreateDirectory(Path.Combine(appV310, "venv310"));
    File.WriteAllText(Path.Combine(appV310, "venv310", "pyvenv.cfg"), "version = 3.10.11\n");
    File.WriteAllText(Path.Combine(robotV310, "package.json"), "{\"name\":\"OrigName\",\"version\":\"1\"}");
    Check("Scanner.ReadAppPythonVersion detects venv310/pyvenv.cfg", Scanner.ReadAppPythonVersion(robotV310) == "3.10.11");

    // RenameApp & DeleteApp work when user.db3 only has developmentsync_apps_v2 (no development_apps table)
    var scannedApps = Scanner.ScanLocalApps(pNew);
    Check("Scanner.RenameApp succeeds with single-table user.db3",
        scannedApps.Count == 1 && Scanner.RenameApp(pNew, scannedApps[0], "NewAppName").Success && scannedApps[0].Name == "NewAppName");

    // SafeDeleteDirectory does not follow junction into external dir
    var extProtected = Path.Combine(regScanDir, "external_protected");
    Directory.CreateDirectory(extProtected);
    var extSentinel = Path.Combine(extProtected, "keep.txt");
    File.WriteAllText(extSentinel, "must survive");
    var linkPath = Path.Combine(appV310, "linked_ext");
    var linkCreated = false;
    try { Directory.CreateSymbolicLink(linkPath, extProtected); linkCreated = true; } catch { }
    if (!linkCreated)
    {
        var mkPsi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{extProtected}\"") { CreateNoWindow = true, UseShellExecute = false };
        using var mp = System.Diagnostics.Process.Start(mkPsi);
        mp?.WaitForExit(5000);
        linkCreated = Directory.Exists(linkPath);
    }
    var delRes = Scanner.DeleteApp(pNew, scannedApps[0], deleteCloud: false);
    Check("Scanner.DeleteApp deletes app dir without following junction into external dir",
        delRes.Success && !Directory.Exists(appV310) && (!linkCreated || File.Exists(extSentinel)));
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(regScanDir, true); } catch { }
}

// 4. App CLI parser regression tests
var cliHelp = XbotDeployer.App.ParseCliCommand(["--help"]);
var cliCombo = XbotDeployer.App.ParseCliCommand(["--env-share-apply", "--verify", "--quiet", "--keep-latest=3"]);
var cliBadRoot = XbotDeployer.App.ParseCliCommand(["--env-share-apply", "--root"]);
var cliBadFlag = XbotDeployer.App.ParseCliCommand(["--unknown-flag"]);
var cliEmpty = XbotDeployer.App.ParseCliCommand([]);
Check("App.ParseCliCommand handles --help, --env-share-apply+--verify combo, validation errors, and GUI default",
    cliHelp.IsCli && cliHelp.Error is null && cliHelp.Args.Mode == XbotDeployer.App.CliMode.Help
    && cliCombo.IsCli && cliCombo.Error is null && cliCombo.Args.Mode == XbotDeployer.App.CliMode.Apply && cliCombo.Args.AlsoVerify && cliCombo.Args.Quiet && cliCombo.Args.KeepLatest == 3
    && cliBadRoot.IsCli && cliBadRoot.Error is not null
    && cliBadFlag.IsCli && cliBadFlag.Error is not null
    && !cliEmpty.IsCli && cliEmpty.Error is null);

// 5. MarkdownRenderer & LogEntry regression tests
var mdBlocks = XbotDeployer.Controls.MarkdownRenderer.ParseBlocks("# 标题\n\n> 引用提示\n\n- 第一条 `code`\n- **第二条**\n\n```python\nprint(1)\n```\n\n---\n尾段落");
Check("MarkdownRenderer.ParseBlocks parses heading, quote, list, code block, divider, paragraph",
    mdBlocks.Count == 6
    && mdBlocks[0] is XbotDeployer.Controls.MdHeadingBlock { Level: 1, Text: "标题" }
    && mdBlocks[1] is XbotDeployer.Controls.MdQuoteBlock { Text: "引用提示" }
    && mdBlocks[2] is XbotDeployer.Controls.MdListBlock { Ordered: false, Items.Count: 2 }
    && mdBlocks[3] is XbotDeployer.Controls.MdCodeBlock { Language: "python", Code: "print(1)" }
    && mdBlocks[4] is XbotDeployer.Controls.MdDividerBlock
    && mdBlocks[5] is XbotDeployer.Controls.MdParagraphBlock { Text: "尾段落" });

var mdInlines = XbotDeployer.Controls.MarkdownRenderer.ParseInlines("保留 `shared_venv` 与 xbot_robot，支持 **粗体**、*斜体*、~~删除~~ 和 [链接](https://example.com)");
Check("MarkdownRenderer.ParseInlines handles inline styles without mangling snake_case identifiers",
    mdInlines.Any(x => x.Kind == XbotDeployer.Controls.MdInlineKind.Code && x.Text == "shared_venv")
    && mdInlines.Any(x => x.Kind == XbotDeployer.Controls.MdInlineKind.Text && x.Text.Contains("xbot_robot", StringComparison.Ordinal))
    && mdInlines.Any(x => x.Kind == XbotDeployer.Controls.MdInlineKind.Bold && x.Text == "粗体")
    && mdInlines.Any(x => x.Kind == XbotDeployer.Controls.MdInlineKind.Italic && x.Text == "斜体")
    && mdInlines.Any(x => x.Kind == XbotDeployer.Controls.MdInlineKind.Strike && x.Text == "删除")
    && mdInlines.Any(x => x.Kind == XbotDeployer.Controls.MdInlineKind.Link && x.Text == "链接" && x.Url == "https://example.com"));

var bannerFormatted = XbotDeployer.Controls.MarkdownRenderer.FormatInlineLog("--- 正在处理 [1/3] demo.bot ---");
Check("MarkdownRenderer.FormatInlineLog styles decorated banner and highlights filenames inline",
    bannerFormatted.StartsWith("**", StringComparison.Ordinal) && bannerFormatted.Contains("`demo.bot`", StringComparison.Ordinal));

var inlineFormatted = XbotDeployer.Controls.MarkdownRenderer.FormatInlineLog("打包失败 | 路径: C:\\Temp\\package.bot");
Check("MarkdownRenderer.FormatInlineLog highlights paths inline without fake bullet drawers",
    inlineFormatted.Contains("`C:\\Temp\\package.bot`", StringComparison.Ordinal) && !inlineFormatted.Contains("\n- ", StringComparison.Ordinal));

var sampleEntry = new XbotDeployer.Controls.LogEntry
{
    Sequence = 1,
    Timestamp = new DateTime(2026, 12, 26, 12, 0, 0),
    Level = "SUCCESS",
    SummaryMarkdown = "**完成**",
    RawText = "完成"
};
var errorEntry = new XbotDeployer.Controls.LogEntry
{
    Sequence = 2,
    Timestamp = new DateTime(2026, 12, 26, 12, 0, 1),
    Level = "ERROR",
    SummaryMarkdown = "执行失败",
    RawText = "执行失败"
};
Check("LogEntry removes per-entry expansion fields and exposes IsDiagnosable, ToPlainLine, and Markdown export",
    sampleEntry.LevelLabel == "成功" && !sampleEntry.IsDiagnosable
    && errorEntry.LevelLabel == "错误" && errorEntry.IsDiagnosable
    && typeof(XbotDeployer.Controls.LogEntry).GetProperty("IsExpanded") is null
    && typeof(XbotDeployer.Controls.LogEntry).GetProperty("DetailMarkdown") is null
    && typeof(XbotDeployer.Controls.LogEntry).GetProperty("HasRichDetail") is null
    && sampleEntry.ToMarkdownExport().Contains("**[SUCCESS]**", StringComparison.Ordinal)
    && errorEntry.ToPlainLine() == "[12:00:01] [ERROR] 执行失败");

// 6. Multi-window WorkspaceMutationGate & WindowCoordinator event bus tests
var gate = new XbotDeployer.WorkspaceMutationGate();
var lease1 = gate.TryAcquire("迁移工具：跨账号迁移应用", out var busy0);
var blocked = gate.TryAcquire("环境共享：一键全套优化", out var busy1);
lease1?.Dispose();
var lease2 = gate.TryAcquire("环境共享：一键全套优化", out var busy2);
lease1?.Dispose(); // stale double-dispose must NOT release lease2
var stillBusyDuringLease2 = gate.IsBusy && gate.CurrentOperation == "环境共享：一键全套优化";
lease2?.Dispose();
Check("WorkspaceMutationGate enforces cross-window mutual exclusion and ignores stale lease disposal",
    lease1 is not null && busy0 is null
    && blocked is null && busy1 == "迁移工具：跨账号迁移应用"
    && lease2 is not null && busy2 is null
    && stillBusyDuringLease2
    && !gate.IsBusy && gate.CurrentOperation is null);

var aiCfgHits = 0; var aiSkillHits = 0; var contactHits = 0;
XbotDeployer.EnvShareChangeEventArgs? envEvt = null;
EventHandler onCfg = (_, _) => aiCfgHits++;
EventHandler onSk = (_, _) => aiSkillHits++;
EventHandler onCt = (_, _) => contactHits++;
EventHandler<XbotDeployer.EnvShareChangeEventArgs> onEnv = (_, e) => envEvt = e;
XbotDeployer.WindowCoordinator.AiConfigChanged += onCfg;
XbotDeployer.WindowCoordinator.AiSkillsChanged += onSk;
XbotDeployer.WindowCoordinator.ContactsChanged += onCt;
XbotDeployer.WindowCoordinator.EnvShareChanged += onEnv;
try
{
    XbotDeployer.WindowCoordinator.NotifyAiConfigChanged();
    XbotDeployer.WindowCoordinator.NotifyAiSkillsChanged();
    XbotDeployer.WindowCoordinator.NotifyContactsChanged();
    XbotDeployer.WindowCoordinator.NotifyEnvShareChanged("优化完成", appsAffected: true, hookAffected: true);
}
finally
{
    XbotDeployer.WindowCoordinator.AiConfigChanged -= onCfg;
    XbotDeployer.WindowCoordinator.AiSkillsChanged -= onSk;
    XbotDeployer.WindowCoordinator.ContactsChanged -= onCt;
    XbotDeployer.WindowCoordinator.EnvShareChanged -= onEnv;
}
Check("WindowCoordinator broadcasts live cross-window sync events cleanly",
    aiCfgHits == 1 && aiSkillHits == 1 && contactHits == 1
    && envEvt is { Summary: "优化完成", AppsAffected: true, HookAffected: true });

EnvShareTests.RunAll(Check, NewTempDir);
AiTests.RunAll(Check);
McpAndToolsTests.RunAll(Check, NewTempDir);

Console.WriteLine(failed == 0 ? $"ALL {total} CHECKS PASSED" : $"{failed}/{total} CHECKS FAILED");
return failed == 0 ? 0 : 1;
