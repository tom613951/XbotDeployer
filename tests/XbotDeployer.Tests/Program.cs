using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using XbotDeployer.Core;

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
    var profileA = Path.Combine(usersRoot, "982934289361092608");
    CreateUserDb(profileA, "legacy@example.com", "user-a@example.com");
    var profileB = Path.Combine(usersRoot, "897404899203534848");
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

Console.WriteLine(failed == 0 ? $"ALL {total} CHECKS PASSED" : $"{failed}/{total} CHECKS FAILED");
return failed == 0 ? 0 : 1;
