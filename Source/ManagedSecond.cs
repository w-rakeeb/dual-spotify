using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

static class ManagedSecond
{
    const string Record = "SecondWindowsAccount.json";
    const string SharedRecord = "SharedWindowsAccount.json";
    const string CatalogRecord = "WindowsProfiles.json";
    const int InstallerRequired = 42;
    const int PackageInvalid = 43;
    const int StartupFailed = 44;
    static readonly int Session = Process.GetCurrentProcess().SessionId;
    static readonly string SharedRoot = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public static bool Configured { get { return SelectedAccount() != null; } }
    public static bool IsShared { get { var account = SelectedAccount(); return account != null && account.SteamHome != null; } }
    public sealed class Account
    {
        public string Name, Sid, Owner, Password, SteamHome, Folder;
        public bool Removed;
        public bool Active { get; set; } // Used when reading the v0.4.0 shared selection.
    }
    public sealed class Catalog
    {
        public List<Account> Accounts = new List<Account>();
        public string Selected;
    }

    internal static string Root(string name) { return Path.Combine(SharedRoot, name); }
    internal static bool ValidName(string name) { return Regex.IsMatch(name ?? "", @"\ADualSpotify_[a-f0-9]{8}\z"); }
    static string PlayerRoot(Account account) { return Root(account.Folder ?? account.Name); }
    static string UserSid { get { return WindowsIdentity.GetCurrent().User.Value; } }
    static string PipeName(string id) { return "DualSpotify.Provision." + id; }
    static Account CreateAccount()
    {
        var owner = new SecurityIdentifier(UserSid);
        var id = Guid.NewGuid().ToString("N");
        var name = "DualSpotify_" + id.Substring(0, 8);
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        Directory.CreateDirectory(Engine.Data);
        using (var pipe = new NamedPipeServerStream(PipeName(id), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security))
        using (var elevated = Process.Start(new ProcessStartInfo(Path.Combine(Engine.Home, "Dual Spotify.exe"),
            "--create-second-user " + id + " " + owner.Value) { UseShellExecute = true, Verb = "runas" }))
        {
            var connection = pipe.BeginWaitForConnection(null, null);
            using (var wait = connection.AsyncWaitHandle)
            {
                if (!wait.WaitOne(35000))
                    throw new IOException("Windows did not finish creating the dedicated Spotify user.");
                pipe.EndWaitForConnection(connection);
            }
            using (var reader = new BinaryReader(pipe, Encoding.UTF8, true))
            using (var writer = new BinaryWriter(pipe, Encoding.UTF8, true))
            {
                if (!reader.ReadBoolean())
                    throw new IOException(reader.ReadString());
                var account = new Account { Name = name, Owner = owner.Value, Sid = reader.ReadString() };
                byte[] plaintext = Encoding.UTF8.GetBytes(reader.ReadString());
                try
                {
                    account.Password = Convert.ToBase64String(ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser));
                    SaveSelection(account);
                    writer.Write(true);
                    writer.Flush();
                    return account;
                }
                finally { Array.Clear(plaintext, 0, plaintext.Length); }
            }
        }
    }

    static Account ReadLegacy(string name)
    {
        var path = Path.Combine(Engine.Data, name);
        return File.Exists(path) ? new JavaScriptSerializer().Deserialize<Account>(File.ReadAllText(path)) : null;
    }

    static Catalog ReadCatalog()
    {
        var path = Path.Combine(Engine.Data, CatalogRecord);
        if (File.Exists(path))
        {
            var saved = new JavaScriptSerializer().Deserialize<Catalog>(File.ReadAllText(path));
            if (saved == null || saved.Accounts == null)
                throw new IOException("The saved Windows profile list could not be read.");
            return saved;
        }
        var catalog = new Catalog();
        var dedicated = ReadLegacy(Record);
        var shared = ReadLegacy(SharedRecord);
        if (dedicated != null) catalog.Accounts.Add(dedicated);
        if (shared != null) catalog.Accounts.Add(shared);
        catalog.Selected = shared != null && shared.Active ? shared.Sid : dedicated == null ? null : dedicated.Sid;
        return catalog;
    }

    static void SaveCatalog(Catalog catalog)
    {
        Engine.WriteDataText(CatalogRecord, new JavaScriptSerializer().Serialize(catalog));
    }

    public static Account[] Profiles() { return ReadCatalog().Accounts.Where(a => a != null && a.Owner == UserSid).ToArray(); }

    public static Account SelectedAccount()
    {
        var catalog = ReadCatalog();
        return catalog.Accounts.FirstOrDefault(a => a != null && a.Owner == UserSid && !a.Removed && a.Sid == catalog.Selected);
    }

    public static Account ReadAccount() { return VerifyAccount(SelectedAccount()); }

    static Account VerifyAccount(Account account)
    {
        if (account == null || account.Owner != UserSid || account.Sid == UserSid || !ValidName(account.Folder ?? account.Name))
            throw new IOException("The saved Second Spotify Windows account could not be verified.");
        if (account.SteamHome != null)
        {
            var steam = SteamWindowsProfile.Read(account.SteamHome);
            if (account.Folder == null || account.Sid != steam.Sid || account.Owner != steam.Owner || account.Name != steam.Name)
                throw new IOException("Locate the original profile in Dual Steam again.");
        }
        else
        {
            if (account.Folder != null || !ValidName(account.Name))
                throw new IOException("The saved Second Spotify Windows account could not be verified.");
            WindowsProfileAccount.VerifyStandard(account.Name, account.Sid, account.Owner);
        }
        if (File.ReadAllText(Path.Combine(PlayerRoot(account), "identity.txt")).Trim() != account.Sid)
            throw new IOException("The saved Second Spotify Windows account could not be verified.");
        return account;
    }

    static void SaveSelection(Account account)
    {
        var catalog = ReadCatalog();
        catalog.Accounts.RemoveAll(a => a != null && a.Sid == account.Sid);
        account.Removed = false;
        catalog.Accounts.Add(account);
        catalog.Selected = account.Sid;
        SaveCatalog(catalog);
    }

    public static void CreateProfile() { CreateAccount(); }

    public static void SelectProfile(string sid)
    {
        var account = VerifyAccount(Profiles().FirstOrDefault(a => a.Sid == sid));
        Request(account, "verify");
        SaveSelection(account);
    }

    public static void SelectSteam(string home)
    {
        var candidate = SteamWindowsProfile.Read(home);
        var saved = Profiles().FirstOrDefault(a => a.Sid == candidate.Sid && a.SteamHome != null);
        if (saved != null && saved.Sid == candidate.Sid && saved.Owner == candidate.Owner &&
            ValidName(saved.Folder) && File.Exists(Path.Combine(PlayerRoot(saved), "identity.txt")) &&
            File.ReadAllText(Path.Combine(PlayerRoot(saved), "identity.txt")).Trim() == candidate.Sid)
            candidate.Folder = saved.Folder;
        else
        {
            candidate.Folder = "DualSpotify_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var owner = new SecurityIdentifier(candidate.Owner);
            var sid = new SecurityIdentifier(candidate.Sid);
            var folder = PlayerRoot(candidate);
            Directory.CreateDirectory(folder, Permissions(owner, sid, FileSystemRights.ReadAndExecute));
            Directory.CreateDirectory(Path.Combine(folder, "State"), Permissions(owner, sid, FileSystemRights.Modify));
            File.WriteAllText(Path.Combine(folder, "identity.txt"), candidate.Sid);
        }
        Request(candidate, "verify");
        SaveSelection(candidate);
    }

    public static void RemoveSelection()
    {
        var catalog = ReadCatalog();
        var account = catalog.Accounts.FirstOrDefault(a => a != null && a.Owner == UserSid && a.Sid == catalog.Selected);
        if (account != null) account.Removed = true;
        catalog.Selected = null;
        SaveCatalog(catalog);
    }

    public static void Verify() { Request(ReadAccount(), "verify"); }

    public static void RemoveDedicated()
    {
        var account = ReadAccount();
        WindowsProfileAccount.Change(account, "remove");
        var catalog = ReadCatalog();
        catalog.Accounts.RemoveAll(a => a != null && a.Sid == account.Sid);
        catalog.Selected = null;
        SaveCatalog(catalog);
    }

    public static int Provision(string id, string ownerSid)
    {
        if (!Regex.IsMatch(id ?? "", "^[a-f0-9]{32}$"))
            return 2;
        var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(admin))
            return 2;
        var owner = new SecurityIdentifier(ownerSid);
        var name = "DualSpotify_" + id.Substring(0, 8);
        var folder = Root(name);
        bool newUser = false, committed = false;
        using (var pipe = new NamedPipeClientStream(".", PipeName(id), PipeDirection.InOut))
        {
            pipe.Connect(15000);
            using (var writer = new BinaryWriter(pipe, Encoding.UTF8, true))
            using (var reader = new BinaryReader(pipe, Encoding.UTF8, true))
            try
            {
                if (Directory.Exists(folder))
                    throw new IOException("The generated setup folder already exists.");
                byte[] random = new byte[32];
                using (var generator = RandomNumberGenerator.Create()) generator.GetBytes(random);
                var password = Convert.ToBase64String(random) + "!aA9";
                Array.Clear(random, 0, random.Length);
                var user = new UserInfo { Name = name, Password = password, Privilege = 1,
                    Comment = "Second Spotify desktop profile", Flags = 0x10201 };
                uint invalid;
                Check(NetUserAdd(null, 1, ref user, out invalid), "Create the Spotify Windows user");
                newUser = true;
                var sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier));
                var users = (NTAccount)new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null).Translate(typeof(NTAccount));
                var group = users.Value.Substring(users.Value.LastIndexOf('\\') + 1);
                var member = new LocalGroupMember { DomainAndName = Environment.MachineName + "\\" + name };
                int result = NetLocalGroupAddMembers(null, group, 3, ref member, 1);
                if (result != 1378)
                    Check(result, "Add the Spotify Windows user to Users");
                Directory.CreateDirectory(folder, Permissions(owner, sid, FileSystemRights.ReadAndExecute));
                Directory.CreateDirectory(Path.Combine(folder, "State"), Permissions(owner, sid, FileSystemRights.Modify));
                File.WriteAllText(Path.Combine(folder, "identity.txt"), sid.Value);
                writer.Write(true);
                writer.Write(sid.Value);
                writer.Write(password);
                writer.Flush();
                committed = reader.ReadBoolean();
                return committed ? 0 : 1;
            }
            catch (Exception ex)
            {
                try { writer.Write(false); writer.Write(ex.Message); writer.Flush(); }
                catch (IOException) { }
                return 1;
            }
            finally
            {
                if (newUser && !committed)
                    NetUserDel(null, name);
            }
        }
    }

    static DirectorySecurity Permissions(SecurityIdentifier owner, SecurityIdentifier user, FileSystemRights rights)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { owner, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(user, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    static void Check(int error, string operation)
    {
        if (error != 0)
            throw new IOException(operation + ": " + new Win32Exception(error).Message);
    }

    public static void Open(bool minimized) { OpenWithProgress(minimized, null); }

    public static void OpenWithProgress(bool minimized, Action<string> progress)
    {
        OpenOrRepair(minimized, false, progress);
    }

    public static void Repair(Action<string> progress)
    {
        OpenOrRepair(false, true, progress);
    }

    static void OpenOrRepair(bool minimized, bool repair, Action<string> progress)
    {
        var account = ReadAccount();
        var root = PlayerRoot(account);
        var repairAction = minimized ? "repair-minimized" : "repair";
        var action = repair ? repairAction : minimized ? "minimized" : "open";
        var package = Path.Combine(root, SpotifyClientPackage.FileName);
        if (progress != null) progress(repair ? "Repairing Second Spotify…" : "Opening Spotify…");
        var status = Request(account, action);
        if (status == StartupFailed && !repair)
        {
            if (progress != null) progress("Repairing Second Spotify…");
            status = Request(account, repairAction);
        }
        if (status != 0)
        {
            var prepared = false;
            if (!repair && status == InstallerRequired && Engine.DesktopAvailable)
            {
                try
                {
                    SpotifyClientPackage.Create(Path.GetDirectoryName(Engine.Spotify), package);
                    prepared = true;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (CryptographicException) { }
            }
            if (!prepared)
            {
                if (progress != null) progress("Downloading Spotify for the selected Windows profile…");
                Request(account, "prepare", progress);
            }
            if (progress != null) progress("Restoring Spotify files…");
            if (Request(account, repairAction) != 0)
                throw new IOException("Second Spotify still could not open after repair. Use Settings → Save diagnostics to capture the error.");
        }
        Task.Run(() => {
            try { SpotifyClientPackage.CheckForRefresh(root, () => Request(account, "refresh")); }
            catch (Exception ex) { Trace.WriteLine(ex.Message); }
        });
    }

    public static void Quit() { if (Configured) Request(ReadAccount(), "quit"); }

    static int Request(Account account, string action, Action<string> progress = null)
    {
        var id = Guid.NewGuid().ToString("N");
        if (action != "prepare" && action != "refresh")
            return RunRequest(account, action, id);

        var root = PlayerRoot(account);
        var installer = Path.Combine(root, id + ".installer.exe");
        var tagFile = Path.Combine(root, "client-update-etag.txt");
        var previousTag = action == "refresh" && File.Exists(tagFile) ? File.ReadAllText(tagFile) : null;
        try
        {
            // Download in the calling Windows account. Only the extraction
            // needs the alternate logon, so it can work with a different proxy.
            var tag = SpotifyRuntime.Fetch(installer, progress, previousTag);
            if (tag == null) return 0;
            if (progress != null) progress("Preparing Spotify files…");
            var status = RunRequest(account, action, id);
            if (status == 0 && action == "refresh") File.WriteAllText(tagFile, tag);
            return status;
        }
        finally { if (File.Exists(installer)) File.Delete(installer); }
    }

    static int RunRequest(Account account, string action, string id)
    {
        var root = PlayerRoot(account);
        var source = Path.Combine(Engine.Home, "Dual Spotify.exe");
        string build;
        using (var file = File.OpenRead(source))
        using (var sha = SHA256.Create())
            build = BitConverter.ToString(sha.ComputeHash(file), 0, 8).Replace("-", "").ToLowerInvariant();
        var version = typeof(ManagedSecond).Assembly.GetName().Version.ToString(3);
        var copy = Path.Combine(root, "Dual Spotify Profile " + version + "-" + build + ".exe");
        if (!File.Exists(copy))
        {
            var staged = copy + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, staged);
                try { File.Move(staged, copy); }
                catch (IOException) { if (!File.Exists(copy)) throw; }
            }
            finally { if (File.Exists(staged)) File.Delete(staged); }
        }
        DesktopAccess.Grant(account.Sid);
        var readyPath = Path.Combine(root, "State", id + ".ready");
        var preparing = action == "prepare" || action == "refresh";
        using (var secret = account.SteamHome == null ? DedicatedPassword(account) : SteamWindowsProfile.Password(account.SteamHome))
        {
            var launch = new ProcessStartInfo(copy, "--managed-player " + action + " " + id) {
                WorkingDirectory = root, UserName = account.Name, Domain = Environment.MachineName,
                Password = secret, LoadUserProfile = true, UseShellExecute = false
            };
            using (var child = Process.Start(launch))
            {
                var result = Path.Combine(root, "State", id + ".txt");
                try
                {
                    var timeout = Stopwatch.StartNew();
                    while (!child.WaitForExit(125))
                    {
                        if (File.Exists(readyPath))
                            return 0;
                        if (timeout.ElapsedMilliseconds >= 155000)
                            throw new IOException(preparing ? "Preparing Spotify files timed out." :
                                "The selected Windows profile did not finish opening Spotify. Try opening it again.");
                    }
                    if (!preparing && (child.ExitCode == InstallerRequired || child.ExitCode == PackageInvalid || child.ExitCode == StartupFailed))
                        return child.ExitCode;
                    if (child.ExitCode != 0)
                        throw new IOException(File.Exists(result) ? File.ReadAllText(result) : "The independent Spotify player could not be started.");
                    return 0;
                }
                finally
                {
                    if (File.Exists(readyPath)) File.Delete(readyPath);
                    if (File.Exists(result)) File.Delete(result);
                }
            }
        }
    }

    static SecureString DedicatedPassword(Account account)
    {
        byte[] plaintext = ProtectedData.Unprotect(Convert.FromBase64String(account.Password), null, DataProtectionScope.CurrentUser);
        try
        {
            var secret = new SecureString();
            foreach (var ch in Encoding.UTF8.GetString(plaintext)) secret.AppendChar(ch);
            return secret;
        }
        finally { Array.Clear(plaintext, 0, plaintext.Length); }
    }

    public static int RunPlayer(string action, string id)
    {
        var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        var repair = action == "repair" || action == "repair-minimized";
        var minimized = action == "minimized" || action == "repair-minimized";
        if (!ValidName(Path.GetFileName(root)) || !String.Equals(Path.GetDirectoryName(root), SharedRoot, StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(id ?? "", "^[a-f0-9]{32}$") || File.ReadAllText(Path.Combine(root, "identity.txt")).Trim() != UserSid ||
            !repair && !minimized && action != "open" && action != "quit" && action != "verify" &&
            action != "prepare" && action != "refresh")
            return 2;
        var state = Path.Combine(root, "State");
        try
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathRooted(roaming) || !Path.IsPathRooted(local))
                throw new IOException("Windows could not load AppData for the selected Spotify profile.");
            if (action == "verify") return 0;
            // Spotify's installer refuses to extract when this account has the
            // Store edition installed (exit 29). Prepare under Second's existing
            // Windows account, where its standalone client and updates belong.
            if (action == "prepare" || action == "refresh")
            {
                var destination = Path.Combine(state, SpotifyClientPackage.FileName);
                var current = action == "refresh" ?
                    Version.Parse(File.ReadAllText(Path.Combine(state, "client-version.txt"))) : null;
                SpotifyClientPackage.ExtractPackage(Path.Combine(root, id + ".installer.exe"), destination, current);
                return 0;
            }
            var installed = Path.Combine(roaming, @"Spotify\Spotify.exe");
            var storage = Path.Combine(local, "Dual Spotify");
            Directory.CreateDirectory(storage);
            Process ready;
            using (var gate = LockPlayer(storage))
            {
                var status = StartOrRepairPlayer(root, state, installed, local, Path.Combine(storage, "Client"),
                    action, repair, minimized, out ready);
                if (status != 0 || ready == null) return status;
                SavePlayer(state, ready);
            }
            using (ready) KeepWindowsProfileLoaded(state, id, ready);
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(state, id + ".txt"), ex.Message);
            File.WriteAllText(Path.Combine(state, "last-setup-error.txt"), ex.Message);
            return 1;
        }
    }

    static FileStream LockPlayer(string storage)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(Path.Combine(storage, "player.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
            catch (IOException ex)
            {
                if ((ex.HResult & 0xffff) != 32) throw;
                if (elapsed.ElapsedMilliseconds >= 12000)
                    throw new IOException("Second Spotify is already starting or being repaired. Try again when that finishes.");
                Thread.Sleep(150);
            }
        }
    }

    static int StartOrRepairPlayer(string root, string state, string installed, string local, string client, string action,
        bool repair, bool minimized, out Process ready)
    {
        ready = null;
        var extracted = Path.Combine(client, "Spotify.exe");
        // The helper writes and consumes its own package under the same Windows identity.
        var package = Path.Combine(state, SpotifyClientPackage.FileName);
        if (!File.Exists(package)) package = Path.Combine(root, SpotifyClientPackage.FileName);
        var profileArguments = "--mu=" + UserSid + " --disable-desktop-launcher --disable-update-restarts";
        if (repair && !File.Exists(package)) return InstallerRequired;
        using (var current = FindPlayer(state, installed, extracted))
        {
            if (current != null)
            {
                if (action == "quit" || repair)
                {
                    StopPlayer(current, installed, extracted);
                    File.Delete(Path.Combine(state, "player.txt"));
                }
                else
                {
                    RegisterSpotifyProtocol(current.MainModule.FileName, profileArguments);
                    if (action == "open" && current.MainWindowHandle != IntPtr.Zero)
                        Engine.FocusWindow(current.MainWindowHandle);
                    SavePlayer(state, current);
                }
                if (!repair) return 0;
            }
        }
        if (action == "quit")
        {
            File.Delete(Path.Combine(state, "player.txt"));
            return 0;
        }
        SpotifyClientPackage.ProtectProfileUpdateDirectories(local);
        SpotifyClientPackage.RestoreInterruptedInstall(client);
        var complete = SpotifyClientPackage.Complete(client);
        string previous = null;
        var applied = Path.Combine(state, "client-package.txt");
        if (!File.Exists(package))
        {
            if (!complete) return InstallerRequired;
        }
        else
        {
            var revision = Path.GetFileName(Path.GetDirectoryName(package)) + ":" +
                File.GetLastWriteTimeUtc(package).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (repair || !complete || !File.Exists(applied) || File.ReadAllText(applied) != revision)
            {
                try { previous = SpotifyClientPackage.Install(package, client, repair); }
                catch (Exception ex)
                {
                    if (!(ex is IOException) && !(ex is InvalidDataException) && !(ex is ArgumentException))
                        throw;
                    File.WriteAllText(Path.Combine(state, "last-setup-error.txt"), ex.Message);
                    if (!complete || repair) return PackageInvalid;
                }
                File.WriteAllText(applied, revision);
            }
        }
        ready = TryLaunch(state, minimized, extracted, installed, profileArguments);
        if (ready != null)
            return 0;
        if (previous != null && SpotifyClientPackage.Complete(previous))
        {
            var failed = client + ".failed-" + Guid.NewGuid().ToString("N");
            Directory.Move(client, failed);
            try { Directory.Move(previous, client); }
            catch { Directory.Move(failed, client); throw; }
            ready = TryLaunch(state, minimized, extracted, installed, profileArguments);
            if (ready != null)
                return 0;
        }
        File.WriteAllText(Path.Combine(state, "last-setup-error.txt"), "Spotify did not reach a ready window after starting.");
        return StartupFailed;
    }

    static void StopPlayer(Process player, string installed, string extracted)
    {
        if (player.HasExited || (player.CloseMainWindow() && player.WaitForExit(4500))) return;
        if (player.HasExited) return;
        // Closing Spotify's window can hide it to the tray instead of ending the process.
        if (!IsPlayer(player, installed, extracted, player.Id) && !player.HasExited)
            throw new IOException("Windows could not verify the Second Spotify process before closing it.");
        try { player.Kill(); }
        catch (InvalidOperationException) { if (!player.HasExited) throw; }
        if (!player.WaitForExit(5000))
            throw new IOException("Second Spotify did not finish closing. Try again in a moment.");
    }

    static Process TryLaunch(string state, bool minimized, string player, string installed, string profileArguments)
    {
        var arguments = profileArguments + (minimized ? " --minimized" : "");
        var client = Path.GetDirectoryName(player);
        Process child;
        try
        {
            RegisterSpotifyProtocol(player, profileArguments, installed);
            child = Process.Start(new ProcessStartInfo(player, arguments)
                { UseShellExecute = false, WorkingDirectory = client });
        }
        catch (Win32Exception) { return null; }
        using (child)
        {
            var startup = Stopwatch.StartNew();
            while (startup.ElapsedMilliseconds < 50000)
            {
                var inTray = minimized && startup.ElapsedMilliseconds >= 3000 && IsPlayer(child, player, player, child.Id);
                var ready = inTray ? Engine.TryProcess(child.Id) : FindPlayer(state, player, player);
                if (ready != null)
                {
                    if (ready.WaitForExit(1000))
                    {
                        ready.Dispose();
                        return null;
                    }
                    File.WriteAllText(Path.Combine(state, "client-version.txt"), SpotifyClientPackage.ClientVersion(client).ToString());
                    return ready;
                }
                if (child.HasExited && startup.ElapsedMilliseconds > 5000) return null;
                Thread.Sleep(250);
            }
            if (!child.HasExited)
            {
                child.Kill();
                child.WaitForExit(5000);
            }
            return null;
        }
    }

    static Process FindPlayer(string state, string installed, string extracted)
    {
        int pid = PlayerFromState(state);
        Process found = null;
        foreach (var process in Process.GetProcessesByName("Spotify"))
        {
            if (found == null && IsPlayer(process, installed, extracted, pid))
                found = process;
            else
                process.Dispose();
        }
        return found;
    }

    static void RegisterSpotifyProtocol(string player, string profileArguments, string installed = null)
    {
        const string protocol = @"Software\Classes\spotify";
        using (var existing = Registry.CurrentUser.OpenSubKey(protocol + @"\shell\open\command"))
        {
            var current = existing == null ? null : existing.GetValue(null) as string;
            if (!String.IsNullOrWhiteSpace(current) && !Equals(existing.GetValue("DualSpotifyManaged"), 1))
            {
                var target = Engine.Split(current)[0];
                if (!String.Equals(target, player, StringComparison.OrdinalIgnoreCase) &&
                    !String.Equals(target, installed, StringComparison.OrdinalIgnoreCase))
                    return;
            }
        }
        using (var scheme = Registry.CurrentUser.CreateSubKey(protocol))
        {
            scheme.SetValue(null, "URL:Spotify");
            scheme.SetValue("URL Protocol", "");
            using (var command = scheme.CreateSubKey(@"shell\open\command"))
            {
                command.SetValue(null, "\"" + player + "\" " + profileArguments + " --protocol-uri=\"%1\"");
                command.SetValue("DualSpotifyManaged", 1, RegistryValueKind.DWord);
            }
        }
    }

    static void KeepWindowsProfileLoaded(string state, string id, Process player)
    {
        // The alternate logon owns the loaded user hive. Retain it for the player's browser and settings calls.
        File.WriteAllBytes(Path.Combine(state, id + ".ready"), new byte[0]);
        player.WaitForExit();
    }

    static bool IsPlayer(Process process, string installed, string extracted, int knownPid)
    {
        try
        {
            if (process.SessionId != Session ||
                (process.Id != knownPid && process.MainWindowHandle == IntPtr.Zero) ||
                !SpotifyInstallation.IsCurrentUserProcess(process.Id))
                return false;
            var path = process.MainModule.FileName;
            return String.Equals(path, installed, StringComparison.OrdinalIgnoreCase) ||
                String.Equals(path, extracted, StringComparison.OrdinalIgnoreCase);
        }
        catch (Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    static void SavePlayer(string state, Process player)
    {
        File.WriteAllText(Path.Combine(state, "player.txt"), player.Id + "|" + player.StartTime.ToUniversalTime().Ticks);
    }

    public static int Player()
    {
        if (!Configured)
            return 0;
        try
        {
            var id = PlayerFromState(Path.Combine(PlayerRoot(ReadAccount()), "State"));
            return id != 0 && !SpotifyInstallation.IsCurrentUserProcess(id) ? id : 0;
        }
        catch (IOException) { return 0; }
        catch (Win32Exception) { return 0; }
    }

    public static string ReadDiagnostic(string name)
    {
        var account = SelectedAccount();
        if (account == null || !ValidName(account.Folder ?? account.Name)) return null;
        var path = Path.Combine(PlayerRoot(account), "State", name);
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    static int PlayerFromState(string state)
    {
        try
        {
            var path = Path.Combine(state, "player.txt");
            if (!File.Exists(path))
                return 0;
            var parts = File.ReadAllText(path).Split('|');
            int pid;
            long started;
            if (parts.Length != 2 || !Int32.TryParse(parts[0], out pid) || !Int64.TryParse(parts[1], out started))
                return 0;
            using (var process = Engine.TryProcess(pid))
                if (process != null && process.SessionId == Session &&
                    process.ProcessName.Equals("Spotify", StringComparison.OrdinalIgnoreCase) &&
                    MatchesStartTime(process, started))
                    return pid;
        }
        catch (Win32Exception) { }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        return 0;
    }

    static bool MatchesStartTime(Process process, long started)
    {
        try { return process.StartTime.ToUniversalTime().Ticks == started; }
        catch (Win32Exception)
        {
            using (var current = new ManagementObject("Win32_Process.Handle='" + process.Id + "'"))
            {
                try
                {
                    var date = current["CreationDate"] as string;
                    return date != null && ManagementDateTimeConverter.ToDateTime(date).ToUniversalTime().Ticks == started - started % 10;
                }
                catch (ManagementException) { return false; }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct UserInfo
    {
        public string Name, Password;
        public uint PasswordAge, Privilege;
        public string Home, Comment;
        public uint Flags;
        public string Script;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct LocalGroupMember { public string DomainAndName; }
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern int NetUserAdd(string server, uint level, ref UserInfo info, out uint invalid);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern int NetUserDel(string server, string name);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern int NetLocalGroupAddMembers(string server, string group, uint level,
        ref LocalGroupMember member, uint count);
}
