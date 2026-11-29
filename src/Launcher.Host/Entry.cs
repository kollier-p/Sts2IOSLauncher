using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using Launcher.Core;
using Launcher.Steam;
using SteamKit2.Authentication;

namespace Launcher.Host;

// Entry points called by the native Mono host.
public static class Entry
{
    static readonly object Sync = new();
    static PayloadStore? store;
    static LaunchProfiles? profiles;
    static LaunchProfile? activeProfile;
    static LaunchProfilePaths? launchProfilePaths;
    static bool launchHasEnabledMods, launchSafeMode;
    static GameLaunchOptions launchOptions = new();
    static GameWebDavSync? gameWebDav;
    static string documents = "", managed = "";
    static CancellationTokenSource? active;
    static TaskCompletionSource<string>? prompt;
    static long promptId;
    static string? assemblyRoot, adapterRoot, releaseInfo;
    static Assembly? loadedGame;
    static InstallReceipt? current;
    static InstallReceipt? profileVersion;
    static State state = new("idle", "No game installed");
    static volatile SavedSteamLogin? steamLogin;

    sealed record SavedSteamLogin(SteamIdentity Identity, bool Persistent);
    sealed record Choice(string Value, string Title, string Detail, string? Thumbnail = null, string? Badge = null,
        bool? IsOn = null);
    sealed record State(string Stage, string Message, long Completed = 0, long Total = 0, double Speed = 0,
        string? Eta = null, string? Prompt = null, Choice[]? Choices = null, long PromptId = 0,
        string? Installed = null, string? Profile = null, string? SteamAccount = null, bool SteamSessionTemporary = false,
        string? WorkshopSection = null, Choice[]? WorkshopSections = null);
    sealed record Request(string? Username, string? Password, string Branch, string? Manifest, string? BetaPassword);

    static void Publish(State next)
    {
        lock (Sync) state = next;
        HostDiagnostics.Stage(next.Stage);
    }

    static string Str(nint pointer) => Marshal.PtrToStringUTF8(pointer) ?? "";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int Initialize(nint payloadRoot, nint docs, nint bundled)
    {
        try
        {
            store = new PayloadStore(Str(payloadRoot));
            documents = Str(docs);
            managed = Str(bundled);
            Directory.CreateDirectory(documents);
            HostDiagnostics.Initialize(Path.Combine(documents, "LauncherLogs"));
            GameMemory.RaiseProcessLimit();
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                HostDiagnostics.Fatal(args.IsTerminating ? "unhandled exception ending the game" : "unhandled exception",
                    args.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (_, args) =>
                HostDiagnostics.Fatal("unobserved task exception", args.Exception);
            try { LaunchCopy.RemoveInterruptedCopies(documents); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            { HostDiagnostics.Error("recover launch copy", error); }
            var support = Path.GetDirectoryName(store.Root)!;
            profiles = new LaunchProfiles(Path.Combine(support, "LaunchProfiles.json"), documents);
            try { activeProfile = profiles.Current(); }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            { HostDiagnostics.Error("read launch profiles", error); }
            AssemblyLoadContext.Default.Resolving += Resolve;
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += NativeLibraries.Resolve;
            if (OperatingSystem.IsIOS())
            {
                try
                {
                    if (SteamVault.Load() is { } session) steamLogin = new(session, true);
                }
                catch (Exception error) { HostDiagnostics.Error("restore Steam login", error); }
            }
            try
            {
                current = store.Current();
                profileVersion = activeProfile?.PayloadId is string boundId ? store.FindVersion(boundId) : null;
                Publish(activeProfile is null
                    ? new("error", "The active launch profile could not be read.")
                    : activeProfile.PayloadId is not null && profileVersion is null
                    ? new("error", "The pinned game version is unavailable. Choose another version for this profile.")
                    : new("idle", current is null ? "Install or import the game to get started." : "Ready to play."));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                HostDiagnostics.Error("read installation", error);
                Publish(new("error", "The active installation is unavailable. Select an installed version or install again."));
            }
            return 0;
        }
        catch (Exception error)
        {
            HostDiagnostics.Error("initialize", error);
            return -1;
        }
    }

    static Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
    {
        var simpleName = name.Name;
        if (simpleName is null || simpleName.StartsWith("System.", StringComparison.Ordinal) ||
            simpleName is "System" or "mscorlib" or "netstandard" ||
            simpleName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;

        foreach (var directory in new[] { adapterRoot, assemblyRoot })
        {
            if (directory is null) continue;
            var path = Path.Combine(directory, simpleName + ".dll");
            if (File.Exists(path)) return context.LoadFromAssemblyPath(path);
        }
        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int CopyStatus(nint buffer, int capacity)
    {
        byte[] json;
        var login = steamLogin;
        lock (Sync) json = JsonSerializer.SerializeToUtf8Bytes(state with
        {
            Installed = (activeProfile?.PayloadId is null ? current : profileVersion)?.DisplayName(),
            Profile = activeProfile?.Name,
            SteamAccount = login?.Identity.AccountName,
            SteamSessionTemporary = login is { Persistent: false },
            WorkshopSection = workshopSection,
            WorkshopSections = workshopSection is null ? null : WorkshopSections
        });
        if (buffer == 0 || capacity <= json.Length) return -json.Length - 1;
        Marshal.Copy(json, 0, buffer, json.Length);
        Marshal.WriteByte(buffer, json.Length, 0);
        return json.Length;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BeginDownload(nint input)
    {
        try
        {
            var request = JsonSerializer.Deserialize<Request>(Str(input)) ?? throw new InvalidDataException();
            if (!string.IsNullOrEmpty(request.Password) && string.IsNullOrWhiteSpace(request.Username))
                return -2;
            ulong? exact = null;
            if (!string.IsNullOrWhiteSpace(request.Manifest))
            {
                if (!ulong.TryParse(request.Manifest.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
                    return -3;
                exact = id;
            }
            return Start("Download", new("auth", "Connecting to Steam…"),
                (payloads, ct) => Download(payloads, request, exact, ct)) ? 0 : -4;
        }
        catch
        {
            return -1;
        }
    }

    static async Task<State> Download(PayloadStore payloads, Request request, ulong? exact, CancellationToken ct)
    {
        await using var session = await OpenSteamAsync(ct, request.Username, request.Password);

        var branch = string.IsNullOrWhiteSpace(request.Branch) ? "public" : request.Branch.Trim();
        IReadOnlyList<SteamSession.GameBranch>? branches = null;
        if (branch == "?")
        {
            branches = await session.ListBranchesAsync(ct);
            var choices = branches.Where(b => b.ManifestId.HasValue || b.PasswordRequired)
                .Select(b =>
                {
                    var manifest = b.PasswordRequired ? "Password required" : $"Manifest {b.ManifestId}";
                    var description = new string(b.Description.Where(character => !char.IsControl(character)).Take(160).ToArray());
                    return new Choice(b.Name, b.Name, description.Length == 0 ? manifest : $"{manifest}\n{description}");
                }).ToArray();
            if (choices.Length == 0) return new("error", "Steam returned no branches with a Windows depot manifest.");
            branch = await Ask("branch", "Select a Steam branch", ct, choices);
            if (!choices.Any(choice => choice.Value == branch)) throw new InvalidDataException("Invalid Steam branch selection.");
        }

        var beta = request.BetaPassword;
        if (string.IsNullOrEmpty(beta) && branch != "public")
        {
            branches ??= await session.ListBranchesAsync(ct);
            if (branches.Any(b => b.Name == branch && b.PasswordRequired))
                beta = await Ask("password", "Private beta password", ct);
        }

        var reporter = new DirectProgress<DownloadProgress>(p =>
        {
            var message = p.Stage switch
            {
                "resolve" => "Checking Steam ownership and manifest…",
                "download" => "Downloading game files…",
                "process" => "Verifying and installing the game…",
                _ => "Finishing installation…"
            };
            Publish(new(p.Stage, message, p.Completed, p.Total, p.BytesPerSecond, p.Remaining?.ToString(@"hh\:mm\:ss")));
        });
        var receipt = await session.DownloadAndInstallAsync(payloads, branch, exact, reporter, ct, beta);
        return SetCurrent(receipt, "Steam installation complete.");
    }

    static async Task<SteamSession> OpenSteamAsync(CancellationToken ct, string? username = null, string? password = null)
    {
        var saved = steamLogin;
        var account = username?.Trim();
        var savedAccountMatches = saved is not null && (string.IsNullOrEmpty(account) ||
            string.Equals(saved.Identity.AccountName, account, StringComparison.OrdinalIgnoreCase));
        var expired = false;
        if (saved is not null && savedAccountMatches && string.IsNullOrEmpty(password))
        {
            Publish(new("auth", "Connecting with your saved Steam session…"));
            try
            {
                return await ConnectSteamAsync(async session =>
                {
                    await session.LogOnAsync(saved.Identity, true, ct);
                    if (!saved.Persistent) RememberSteamLogin(saved.Identity);
                });
            }
            catch (SteamLogOnException error) when (error.RequiresSignIn)
            {
                expired = true;
                account = saved.Identity.AccountName;
                steamLogin = null;
                try { SteamVault.Clear(); }
                catch (Exception clearError) { HostDiagnostics.Error("clear expired Steam login", clearError); }
            }
        }

        if (string.IsNullOrEmpty(account)) account = (await Ask("steam-user", "Enter your Steam account name", ct)).Trim();
        if (account.Length == 0) throw new ArgumentException("Enter your Steam account name.");
        if (string.IsNullOrEmpty(password)) password = await Ask("steam-password", expired
            ? $"Your session expired. Enter the Steam password for {account}." : $"Enter the Steam password for {account}.", ct);
        if (password.Length == 0) throw new ArgumentException("Enter your Steam password.");
        var guardData = string.Equals(saved?.Identity.AccountName, account, StringComparison.OrdinalIgnoreCase)
            ? saved?.Identity.GuardData : null;
        Publish(new("auth", "Signing in to Steam…"));
        return await ConnectSteamAsync(async session =>
        {
            var identity = await session.AuthenticateAsync(account, password, new Guard(ct), guardData, true, ct);
            RememberSteamLogin(identity);
        });
    }

    static async Task<SteamSession> ConnectSteamAsync(Func<SteamSession, Task> signIn)
    {
        var session = new SteamSession();
        try
        {
            await signIn(session);
            return session;
        }
        catch
        {
            try { await session.DisposeAsync(); }
            catch (Exception error) { HostDiagnostics.Error("disconnect Steam after sign-in failure", error); }
            throw;
        }
    }

    static void RememberSteamLogin(SteamIdentity identity)
    {
        try
        {
            SteamVault.Save(identity);
            steamLogin = new(identity, true);
        }
        catch (Exception error)
        {
            steamLogin = new(identity, false);
            HostDiagnostics.Error("save Steam login", error);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BeginImport(nint input)
    {
        var path = Str(input);
        if (!Path.IsPathFullyQualified(path)) return -2;
        return Start("Archive import", new("import", "Opening game archive…"), async (payloads, ct) =>
        {
            var receipt = await ArchiveImport.ImportAsync(payloads, path,
                (done, total) => Publish(new("import", "Importing game files…", done, total)), ct);
            return SetCurrent(receipt, "Archive installation complete.");
        }) ? 0 : -1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BrowseVersions() => Start("Version selection", new("versions", "Reading installed versions…"),
        async (payloads, ct) =>
        {
            try { payloads.CompleteVersionRemovals(ct); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            { HostDiagnostics.Error("finish removing version", error); }
            var installations = payloads.InstalledVersions();
            var choices = installations.Select(receipt => new Choice(receipt.PayloadId,
                receipt.DisplayName(), receipt.InventorySha256 is null ? "Reinstall required" :
                    receipt.PayloadId == current?.PayloadId ? "Current installation" :
                    receipt.DepotId == Payload.WindowsDepot ? "Steam installation" : "Imported archive")).ToArray();
            if (choices.Length == 0) return new("idle", "No installed versions found.");
            var selection = await Ask("version", "Installed versions", ct, choices);
            var selected = installations.SingleOrDefault(receipt => receipt.PayloadId == selection);
            if (selected is null) throw new InvalidDataException("Invalid installed version selection.");
            var actions = new List<Choice>();
            var isCurrent = selection == current?.PayloadId;
            if (!isCurrent && selected.InventorySha256 is not null)
                actions.Add(new("activate", "Set as global version", "Use this version for profiles without a binding"));
            if (activeProfile is { Id: not "default" } && selected.InventorySha256 is not null)
                actions.Add(new("bind", "Use for this launch profile", activeProfile.Name));
            if (!isCurrent && profiles?.List().Any(profile => profile.PayloadId == selection) != true)
                actions.Add(new("remove", "Remove version", "Delete this inactive installation"));
            if (actions.Count == 0) return new("idle", "This version is in use.");
            var action = await Ask("version-action", selected.DisplayName(), ct, actions.ToArray());
            if (!actions.Any(choice => choice.Value == action)) throw new InvalidDataException("Invalid version action.");
            if (action == "bind" && activeProfile is { Id: not "default" } && selected.InventorySha256 is not null)
            {
                ct.ThrowIfCancellationRequested();
                SetProfile(profiles!.BindVersion(activeProfile.Id, selection), selected);
                return new("idle", "Game version bound to the active launch profile.");
            }
            if (action == "remove")
            {
                var confirmation = await Ask("remove-version", "Remove this game version?", ct,
                    [new("keep", "Keep version", "Return to the launcher"), new("remove", "Remove version", selected.DisplayName())]);
                if (confirmation != "remove") return new("idle", "Version kept.");
                Publish(new("remove", "Removing the inactive installation…"));
                payloads.RemoveVersion(selection, ct);
                var adapters = RuntimeAdapterDirectory(payloads, selection);
                try { if (Directory.Exists(adapters)) Directory.Delete(adapters, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { HostDiagnostics.Error("remove cached runtime files", error); }
                return new("idle", "Inactive version removed.");
            }
            if (action != "activate" || selected.InventorySha256 is null)
                throw new InvalidDataException("Invalid version action.");
            Publish(new("verify", "Verifying selected installation…"));
            return SetCurrent(payloads.ActivateVersion(selection, ct), "Global game version selected.");
        }) ? 0 : -1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BrowseProfiles() => Start("Launch profile", new("profiles", "Reading launch profiles…"),
        async (payloads, ct) =>
        {
            var stored = profiles ?? throw new InvalidOperationException("Launch profiles are unavailable.");
            var existing = stored.List();
            var choices = existing.Select(profile => new Choice(profile.Id, profile.Name,
                (profile.Id == activeProfile?.Id ? "Active · " : "") +
                (profile.IsolateSaves ? "Isolated saves" : "Shared saves") + " · " +
                (profile.IsolateMods ? "Isolated mods" : "Shared mods") +
                (profile.PayloadId is null ? "" : " · Pinned version"))).ToList();
            choices.Add(new("new", "New profile", "Choose which data to isolate"));
            if (activeProfile?.PayloadId is not null)
                choices.Add(new("unpin", "Follow the global version", activeProfile.Name));
            var selection = await Ask("profile", "Launch profiles", ct, choices.ToArray());
            LaunchProfile profile;
            if (selection == "new")
            {
                var name = (await Ask("profile-name", "Name the launch profile", ct)).Trim();
                if (name.Length is < 1 or > 64 || name.Any(char.IsControl))
                    return new("error", "Enter a profile name between 1 and 64 characters.");
                if (existing.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return new("error", "A profile with that name already exists.");
                var (isolateSaves, isolateMods) = await AskProfileIsolation(ct);
                ct.ThrowIfCancellationRequested();
                profile = stored.Create(name, isolateSaves, isolateMods);
            }
            else if (selection == "unpin" && activeProfile?.PayloadId is not null)
            {
                ct.ThrowIfCancellationRequested();
                profile = stored.BindVersion(activeProfile.Id, null);
            }
            else
            {
                var chosen = existing.SingleOrDefault(item => item.Id == selection) ?? throw new InvalidDataException("Launch profile not found.");
                if (chosen.Id != LaunchProfiles.Default.Id)
                {
                    var action = await Ask("profile-action", chosen.Name, ct,
                        [new("select", "Use this profile", "Select it for the next game launch"),
                         new("rename", "Rename", "Change the name in the launcher"),
                         new("folders", "Change save and mod folders", "Choose shared or isolated storage"),
                         new("remove", "Remove profile", "Remove the profile from the launcher")]);
                    if (action == "rename" || action == "folders")
                    {
                        var name = chosen.Name;
                        var saveIsolation = chosen.IsolateSaves;
                        var modIsolation = chosen.IsolateMods;
                        if (action == "rename")
                        {
                            name = (await Ask("profile-name", "Enter a new profile name", ct)).Trim();
                            if (name.Length is < 1 or > 64 || name.Any(char.IsControl))
                                return new("error", "Enter a profile name between 1 and 64 characters.");
                            if (existing.Any(item => item.Id != chosen.Id && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                                return new("error", "A profile with that name already exists.");
                        }
                        else (saveIsolation, modIsolation) = await AskProfileIsolation(ct);
                        ct.ThrowIfCancellationRequested();
                        var updated = stored.Edit(chosen.Id, name, saveIsolation, modIsolation);
                        if (activeProfile?.Id == updated.Id) SetProfile(updated, profileVersion);
                        return new("idle", $"Updated {updated.Name}.");
                    }
                    if (action == "remove")
                    {
                        var confirm = await Ask("profile-remove", $"Remove {chosen.Name}?", ct,
                            [new("keep", "Keep profile", "Return to the launcher"),
                             new("remove", "Remove profile", "Keep its files in Launcher files")]);
                        if (confirm != "remove") return new("idle", "Launch profile kept.");
                        ct.ThrowIfCancellationRequested();
                        var remaining = stored.Remove(chosen.Id);
                        SetProfile(remaining, remaining.PayloadId is string pin ? payloads.FindVersion(pin) : null);
                        return new("idle", $"Removed {chosen.Name}. Active profile is {remaining.Name}.");
                    }
                    if (action != "select") throw new InvalidDataException("Choose a launch profile action.");
                }
                ct.ThrowIfCancellationRequested();
                profile = stored.Select(selection);
            }
            var bound = profile.PayloadId is string boundId ? payloads.FindVersion(boundId) : null;
            SetProfile(profile, bound);
            return profile.PayloadId is not null && bound is null
                ? new("error", "The pinned game version is unavailable. Choose a version or follow the global version.")
                : new("idle", $"Launch profile selected: {profile.Name}.");
        }) ? 0 : -1;

    static async Task<(bool Saves, bool Mods)> AskProfileIsolation(CancellationToken ct)
    {
        var isolation = await Ask("profile-isolation", "Choose what to isolate", ct,
            [new("both", "Saves and mods", "Separate both directories for this profile"),
             new("saves", "Saves only", "Use shared mods"),
             new("mods", "Mods only", "Use shared saves"),
             new("shared", "Shared saves and mods", "Use the default folders")]);
        return isolation switch
        {
            "both" => (true, true),
            "saves" => (true, false),
            "mods" => (false, true),
            "shared" => (false, false),
            _ => throw new InvalidDataException("Invalid profile mode.")
        };
    }

    static void SetProfile(LaunchProfile profile, InstallReceipt? version)
    {
        lock (Sync)
        {
            activeProfile = profile;
            profileVersion = version;
        }
    }

    static State SetCurrent(InstallReceipt receipt, string message)
    {
        lock (Sync) current = receipt;
        return new("installed", message);
    }

    static GameLaunchOptionsStore OptionsStore(PayloadStore payloads) =>
        new(Payload.SafePath(Path.GetDirectoryName(payloads.Root)!, "GameLaunchOptions.json"));

    static string RuntimeAdapterDirectory(PayloadStore payloads, string payloadId) =>
        Path.Combine(Path.GetDirectoryName(payloads.Root)!, "RuntimeAdapters", payloadId);

    static string MemoryLimitLabel(GameMemoryLimit mode) =>
        GameMemory.DescribeLimit(mode);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BrowseLaunchOptions() => Start("Launch settings", new("settings", "Opening launch settings…"),
        async (payloads, ct) =>
        {
            var options = OptionsStore(payloads);
            var currentOptions = options.Load();
            var installed = activeProfile?.PayloadId is null ? current : profileVersion;
            var adapter = installed is null ? null : RuntimeAdapterDirectory(payloads, installed.PayloadId);
            var preloadMode = !currentOptions.RenderWarmup ? "Off" : !currentOptions.ExtendedWarmup ? "Standard" :
                GameWarmupRecovery.WasInterrupted(adapter) ? "Standard after interrupted Extended preload" : "Extended";
            bool retryExtended = false;
            var action = await Ask("launch-options", "Game launch settings", ct,
                [new("fps", "Frame rate limit", currentOptions.FrameLimit switch
                    { null => "Game setting", 0 => "Uncapped", int fps => $"{fps} FPS" }),
                 new("touch", "Touch as mouse", currentOptions.TouchAsMouse switch
                    { null => "Game setting", true => "On", false => "Off" }),
                 new("warmup", "Startup asset preload", preloadMode),
                 new("texture-optimization", "Optimize textures for iPad", currentOptions.OptimizeTextures ? "On" : "Off"),
                 new("memory", "Game memory limit", MemoryLimitLabel(currentOptions.MemoryLimit)),
                 new("reset", "Restore defaults", "Restore default launch settings")]);
            if (action == "fps")
            {
                var value = await Ask("launch-fps", "Frame rate limit", ct,
                    [new("default", "Game setting", ""), new("30", "30 FPS", ""),
                     new("60", "60 FPS", ""), new("120", "120 FPS", ""), new("0", "Uncapped", "")]);
                currentOptions = currentOptions with
                {
                    FrameLimit = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var fps) ? fps : null
                };
            }
            else if (action == "touch")
            {
                var value = await Ask("launch-touch", "Touch as mouse", ct,
                    [new("default", "Game setting", ""), new("yes", "On", "Send mouse clicks for touch input"),
                     new("no", "Off", "Send touch input directly")]);
                currentOptions = currentOptions with { TouchAsMouse = value == "yes" ? true : value == "no" ? false : null };
            }
            else if (action == "warmup")
            {
                var value = await Ask("launch-warmup", "Startup asset preload", ct,
                    [new("extended", "Extended", "Prepare more card art, shaders, animations and combat effects"),
                     new("standard", "Standard", "Prepare a small set of card materials and combat effects"),
                     new("off", "Off", "Use normal game startup")]);
                currentOptions = currentOptions with { RenderWarmup = value != "off", ExtendedWarmup = value == "extended" };
                retryExtended = value == "extended";
            }
            else if (action == "texture-optimization")
            {
                var value = await Ask("texture-optimization", "Optimize textures for iPad", ct,
                    [new("yes", "On", "Convert desktop textures once per installed version"),
                     new("no", "Off", "Use the installed textures")]);
                currentOptions = currentOptions with { OptimizeTextures = value == "yes" };
            }
            else if (action == "memory")
            {
                var value = await Ask("launch-memory", "Game memory limit", ct,
                    [new("standard", MemoryLimitLabel(GameMemoryLimit.Standard), "Leaves iPadOS and other apps the most memory"),
                     new("extended", MemoryLimitLabel(GameMemoryLimit.Extended),
                         "More room for large mod lists; iPadOS may close background apps"),
                     new("maximum", MemoryLimitLabel(GameMemoryLimit.Maximum),
                         "Most room for the game; background apps and tweaks may be closed, and a very full iPad can freeze or respring")]);
                currentOptions = currentOptions with
                {
                    MemoryLimit = value switch
                    {
                        "extended" => GameMemoryLimit.Extended,
                        "maximum" => GameMemoryLimit.Maximum,
                        _ => GameMemoryLimit.Standard
                    }
                };
            }
            else if (action == "reset")
            {
                currentOptions = new();
                retryExtended = true;
            }
            else throw new InvalidDataException("Choose a launch setting.");
            ct.ThrowIfCancellationRequested();
            options.Save(currentOptions);
            if (retryExtended) GameWarmupRecovery.Clear(adapter);
            return new("idle", "Game launch settings saved.");
        }) ? 0 : -1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BrowseSnapshots() => Start("Save snapshots", new("snapshots", "Reading save snapshots…"),
        async (payloads, ct) =>
        {
            var snapshots = ActiveSnapshots(payloads);
            var list = snapshots.List();
            var choices = new List<Choice> { new("new", "Create snapshot", "Back up the current saves and settings") };
            choices.Add(new("transfer", "Transfer a save slot", "Copy between normal and modded saves"));
            choices.Add(new("retention", "Snapshot retention", snapshots.RetentionLimit() is int limit ? $"Keep the latest {limit}" : "Keep all snapshots"));
            choices.AddRange(list.Select(backup => new Choice(backup.Id,
                backup.Created.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), $"{backup.Reason} · {backup.Files} files")));
            var selection = await Ask("snapshot", "Save snapshots", ct, choices.ToArray());
            if (selection == "new")
            {
                Publish(new("snapshots", "Backing up saves…"));
                return snapshots.Create("Manual snapshot", ct) is null
                    ? new("idle", "There are no saves in this profile to back up.")
                    : new("idle", "Save snapshot created.");
            }
            if (selection == "transfer") return await TransferSaveSlotAsync(snapshots, ct);
            if (selection == "retention") return await SetSnapshotRetentionAsync(snapshots, ct);
            if (!list.Any(backup => backup.Id == selection)) throw new InvalidDataException("Invalid snapshot selection.");
            var action = await Ask("snapshot-action", "Save snapshot", ct,
                [new("keep", "Keep current saves", "Return to the launcher"),
                 new("export", "Export ZIP", "Save an Android-compatible snapshot in Launcher files"),
                 new("delete", "Delete snapshot", "Remove this backup from the launcher"),
                 new("restore", "Back up and restore", "Save the current state before restoring this snapshot")]);
            if (action == "delete")
            {
                var confirm = await Ask("snapshot-delete", "Delete this save snapshot?", ct,
                    [new("keep", "Keep snapshot", ""), new("delete", "Delete snapshot", "")]);
                if (confirm != "delete") return new("idle", "Save snapshot kept.");
                snapshots.Delete(selection, ct);
                return new("idle", "Save snapshot deleted.");
            }
            if (action == "export")
            {
                Publish(new("snapshots", "Verifying and exporting saves…"));
                var destination = snapshots.ExportArchive(selection, Payload.SafePath(documents, "SaveExports"), ct);
                return new("idle", $"Exported {Path.GetFileName(destination)} to Launcher files → SaveExports.");
            }
            if (action != "restore") return new("idle", "Current saves kept.");
            Publish(new("snapshots", "Verifying and restoring saves…"));
            snapshots.Restore(selection, ct);
            return new("idle", "Save snapshot restored.");
        }) ? 0 : -1;

    static async Task<State> SetSnapshotRetentionAsync(SaveSnapshots snapshots, CancellationToken ct)
    {
        var choice = await Ask("snapshot-retention", "How many snapshots should this profile keep?", ct,
            [new("all", "Keep all", ""), new("5", "Keep 5", ""), new("10", "Keep 10", ""),
             new("20", "Keep 20", ""), new("50", "Keep 50", "")]);
        if (choice == "all")
        {
            snapshots.SetRetentionLimit(null, ct);
            return new("idle", "Keeping all snapshots.");
        }
        if (!int.TryParse(choice, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) || limit is < 1 or > 50)
            throw new InvalidDataException("Invalid snapshot retention.");
        var confirm = await Ask("snapshot-retention-confirm", $"Keep the {limit} most recent snapshots?", ct,
            [new("keep", "Keep current setting", ""), new("apply", "Apply limit and remove older backups", "")]);
        if (confirm != "apply") return new("idle", "Snapshot retention settings kept.");
        snapshots.SetRetentionLimit(limit, ct);
        return new("idle", $"Keeping the {limit} most recent snapshots.");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BeginSnapshotImport(nint input)
    {
        var path = Str(input);
        if (!Path.IsPathFullyQualified(path)) return -2;
        return Start("Save snapshot import", new("snapshots", "Verifying save snapshot ZIP…"), (payloads, ct) =>
        {
            var imported = ActiveSnapshots(payloads).ImportArchive(path, ct);
            return Task.FromResult(new State("idle", $"Imported a snapshot with {imported.Files} files. Select it in Snapshots and save slots to restore."));
        }) ? 0 : -1;
    }

    static SaveSnapshots ActiveSnapshots(PayloadStore payloads)
    {
        var profile = activeProfile ?? throw new InvalidOperationException("Select a launch profile first.");
        var saves = profiles!.SnapshotSaveDirectory(profile);
        var support = Path.GetDirectoryName(payloads.Root)!;
        var backups = Payload.SafePath(support, $"SaveSnapshots/{(profile.IsolateSaves ? profile.Id : "shared")}");
        return new SaveSnapshots(saves, backups);
    }

    static async Task<State> TransferSaveSlotAsync(SaveSnapshots snapshots, CancellationToken ct)
    {
        var direction = await Ask("save-transfer", "Transfer a save slot", ct,
            [new("modded", "Normal to modded", "Copy a normal save slot into the modded save tree"),
             new("normal", "Modded to normal", "Copy a modded save slot into the normal save tree")]);
        if (direction is not ("modded" or "normal")) throw new InvalidDataException("Invalid save transfer direction.");
        var selection = await Ask("save-transfer-slot", "Choose the slot to copy", ct,
            [new("1", "Profile 1", ""), new("2", "Profile 2", ""), new("3", "Profile 3", "")]);
        if (!int.TryParse(selection, NumberStyles.None, CultureInfo.InvariantCulture, out var slot) || slot is < 1 or > 3)
            throw new InvalidDataException("Invalid save slot.");
        var destination = direction == "modded" ? "modded" : "normal";
        var action = await Ask("save-transfer-confirm", $"Replace {destination} save slot {slot}?", ct,
            [new("keep", "Keep current saves", "Return to the launcher"),
             new("transfer", "Back up and replace", "The copied save needs its original game version and compatible mods")]);
        if (action != "transfer") return new("idle", "Save slots kept.");
        Publish(new("snapshots", "Backing up and copying the selected save slot…"));
        var count = snapshots.TransferSlot(slot, direction == "modded", ct);
        return count == 0 ? new("idle", "The selected source slot has no saves.") :
            new("idle", $"Copied {count} files into {destination} slot {slot}.");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BrowseWebDav() => Start("WebDAV", new("webdav", "Opening WebDAV settings…"),
        async (payloads, ct) =>
        {
            var profile = activeProfile ?? throw new InvalidOperationException("Select a launch profile first.");
            var settings = WebDavVault.Load();
            var choices = new List<Choice> { new("configure", "Configure connection", "Enter a WebDAV URL and remote save slot") };
            if (settings is not null)
            {
                choices.Add(new("test", "Test connection", $"Remote slot {settings.Slot}"));
                choices.Add(new("automation", "Automatic sync", settings.Automation switch
                {
                    WebDavAutomationMode.PullBeforePlay => "Download before playing",
                    WebDavAutomationMode.SyncBeforePlay => "Sync when starting the game",
                    WebDavAutomationMode.SyncInBackground => "Sync before play and in the background",
                    _ => "Manual"
                }));
                choices.Add(new("pull", "Download saves", "Back up and apply remote changes"));
                choices.Add(new("push", "Upload saves", "Send local save changes"));
                choices.Add(new("forget", "Forget WebDAV connection", "Remove the credentials from Keychain"));
            }
            var action = await Ask("webdav-action", "WebDAV save sync", ct, choices.ToArray());
            if (action == "configure")
            {
                var endpoint = await Ask("webdav-url", "Enter the HTTPS WebDAV collection URL", ct);
                var user = await Ask("webdav-user", "Enter the WebDAV username", ct);
                var password = await Ask("webdav-password", "Enter the WebDAV password", ct);
                var slot = (await Ask("webdav-slot", "Enter the remote save slot", ct)).Trim();
                if (slot.Length == 0) slot = "global";
                var syncSettings = await Ask("webdav-settings", "Include game settings in sync?", ct,
                    [new("no", "Saves only", "Keep device settings local"), new("yes", "Include settings", "Sync settings.save along with saves")]);
                var updated = new WebDavSettings(endpoint, user.Trim(), password, slot, syncSettings == "yes");
                try { updated.BaseUri(); }
                catch (ArgumentException error) { return new("error", error.Message); }
                ct.ThrowIfCancellationRequested();
                WebDavVault.Save(updated);
                return new("idle", "WebDAV connection saved.");
            }
            if (settings is null) throw new InvalidOperationException("A WebDAV connection is required.");
            if (action == "automation")
            {
                var mode = await Ask("webdav-automation", "Automatic WebDAV sync", ct,
                    [new("manual", "Manual", "Sync only from the Saves page"),
                     new("pull", "Download before playing", "Check for new remote saves before launching"),
                     new("sync", "Sync before playing", "Upload saves from the last session, then check for remote changes"),
                     new("background", "Sync before play and in the background", "Try to upload when the game moves to the background")]);
                ct.ThrowIfCancellationRequested();
                WebDavVault.Save(settings with { Automation = mode switch
                {
                    "pull" => WebDavAutomationMode.PullBeforePlay,
                    "sync" => WebDavAutomationMode.SyncBeforePlay,
                    "background" => WebDavAutomationMode.SyncInBackground,
                    _ => WebDavAutomationMode.Manual
                } });
                return new("idle", "WebDAV sync mode saved.");
            }
            if (action == "forget")
            {
                if (WebDavVault.Clear() != 0) throw new IOException("Unable to clear the WebDAV credentials.");
                return new("idle", "WebDAV connection forgotten.");
            }

            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(2) };
            var cloud = new WebDavSaves(http, settings);
            if (action == "test")
            {
                Publish(new("webdav", "Testing WebDAV connection…"));
                await cloud.TestConnectionAsync(ct);
                return new("idle", "WebDAV connection succeeded.");
            }
            if (action is not ("pull" or "push")) throw new InvalidDataException("Invalid WebDAV action.");
            var upload = action == "push";
            var profileKey = profile.IsolateSaves ? profile.Id : "shared";
            var support = Path.GetDirectoryName(payloads.Root)!;
            var saveDirectory = profiles!.SnapshotSaveDirectory(profile);
            var snapshots = Payload.SafePath(support, $"SaveSnapshots/{profileKey}");
            var baseline = Payload.SafePath(support, "WebDavBaselines");
            Publish(new("webdav", "Comparing local and remote saves…"));
            SaveSyncResult result;
            try
            {
                result = await cloud.SyncAsync(saveDirectory, snapshots, baseline, profileKey, upload, false, ct);
            }
            catch (SaveSyncConflictException conflict)
            {
                var preferred = upload ? "Use iPad saves" : "Use WebDAV saves";
                var resolution = await Ask("webdav-conflict", $"{conflict.Count} save files conflict", ct,
                    [new("cancel", "Keep both copies", "Return without syncing"),
                     new("replace", preferred, upload ? "Replace conflicting files on the server" : "Back up local saves before replacing them")]);
                if (resolution != "replace") return new("idle", "WebDAV changes kept on both sides.");
                Publish(new("webdav", "Applying the selected WebDAV changes…"));
                result = await cloud.SyncAsync(saveDirectory, snapshots, baseline, profileKey, upload, true, ct);
            }
            return new("idle", upload ? $"Uploaded {result.Transferred} save files." : $"Downloaded {result.Transferred} save files.");
        }) ? 0 : -1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BrowseSteamCloud() => Start("Steam Cloud", new("cloud", "Opening Steam Cloud…"),
        async (payloads, ct) =>
        {
            var profile = activeProfile ?? throw new InvalidOperationException("Select a launch profile first.");
            var action = await Ask("steam-cloud", "Steam Cloud", ct,
                [new("pull", "Download saves", "Back up and apply remote changes"),
                 new("push", "Upload saves", "Send local save changes to Steam")]);
            if (action is not ("pull" or "push")) throw new InvalidDataException("Invalid Steam Cloud action.");
            var settings = await Ask("steam-cloud-settings", "Include game settings in sync?", ct,
                [new("no", "Saves only", "Keep device settings local"), new("yes", "Include settings", "Sync settings.save along with saves")]);
            await using var session = await OpenSteamAsync(ct);

            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(2) };
            var cloud = session.OpenCloud(http);
            var profileKey = profile.IsolateSaves ? profile.Id : "shared";
            var support = Path.GetDirectoryName(payloads.Root)!;
            var saveDirectory = profiles!.SnapshotSaveDirectory(profile);
            var snapshots = Payload.SafePath(support, $"SaveSnapshots/{profileKey}");
            var history = Payload.SafePath(support, "SteamCloudBaselines");
            var upload = action == "push";
            Publish(new("cloud", "Comparing local and Steam Cloud saves…"));
            var progress = new DirectProgress<SteamCloudDownloadProgress>(download => Publish(new("cloud",
                download.Applying ? $"Backing up and applying {download.TotalFiles} Steam Cloud saves…" :
                $"Downloading Steam Cloud save {download.VerifiedFiles + 1} of {download.TotalFiles}…",
                download.CompletedBytes, download.TotalBytes)));
            SaveSyncResult result;
            try
            {
                result = await cloud.SyncAsync(saveDirectory, snapshots, history, profileKey, settings == "yes", upload, false, ct, progress);
            }
            catch (SaveSyncConflictException conflict)
            {
                var resolution = await Ask("steam-cloud-conflict", $"{conflict.Count} save files conflict", ct,
                    [new("cancel", "Keep both copies", "Return without syncing"),
                     new("replace", upload ? "Use iPad saves" : "Use Steam Cloud saves",
                         upload ? "Replace conflicting files in Steam Cloud" : "Back up local saves before replacing them")]);
                if (resolution != "replace") return new("idle", "Steam Cloud changes kept on both sides.");
                Publish(new("cloud", "Applying the selected Steam Cloud changes…"));
                result = await cloud.SyncAsync(saveDirectory, snapshots, history, profileKey, settings == "yes", upload, true, ct, progress);
            }
            return new("idle", upload ? $"Uploaded {result.Transferred} save files to Steam Cloud." : $"Downloaded {result.Transferred} Steam Cloud save files.");
        }) ? 0 : -1;

    static ModLibrary ActiveMods()
    {
        var profile = activeProfile ?? throw new InvalidOperationException("Select a launch profile first.");
        return new ModLibrary(profiles!.EnsureDirectories(profile).ModsDirectory);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BeginModImport(nint input)
    {
        var path = Str(input);
        if (!Path.IsPathFullyQualified(path)) return -2;
        return Start("Mod import", new("mods", "Checking mod archive…"),
            (_, ct) => ImportModAsync(ActiveMods(), path, ct)) ? 0 : -1;
    }

    static async Task<State> ImportModAsync(ModLibrary library, string path, CancellationToken ct, string? label = null,
        WorkshopOrigin? workshop = null)
    {
        using var incoming = await library.PrepareArchiveAsync(path, ct, label, workshop);
        return await InstallModAsync(library, incoming, ct);
    }

    static async Task<State> InstallModAsync(ModLibrary library, ModLibrary.PreparedImport incoming, CancellationToken ct)
    {
        var previous = library.Replacement(incoming);
        if (previous is not null)
        {
            var decision = await Ask("mod-replacement", "Replace the installed mod package?", ct,
                [new("keep", "Keep installed package", previous.Label), new("replace", "Install replacement", incoming.Label)]);
            if (decision != "replace") return new("idle", "Installed mod package kept.");
        }
        Publish(new("mods", "Installing mod package…"));
        var installed = library.Install(incoming, previous is not null, ct);
        var shared = library.SharedModuleNotes;
        if (shared.Count > 0) HostDiagnostics.Stage($"mod {installed.Label} shares modules: {string.Join("; ", shared)}");
        return new("idle", shared.Count == 0 ? $"Installed {installed.Label}." :
            $"Installed {installed.Label}. Shared modules load once: {string.Join("; ", shared)}.");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BrowseMods() => Start("Mod management", new("mods", "Reading installed mods…"),
        async (_, ct) =>
        {
            var library = ActiveMods();
            var message = "Changes apply the next time the game starts.";
            while (true)
            {
                var installed = library.List();
                var paused = library.LoadingPaused;
                var choices = new List<Choice>
                {
                    new("loading", "Load installed mods", "Applies to this profile’s mod folder", IsOn: !paused),
                    new("presets", "Mod presets", "Save or apply package and module settings"),
                    new("groups", "Browse groups", "Filter installed packages by group")
                };
                choices.AddRange(installed.Select(ModChoice));
                var selected = await Ask("mod", message, ct, choices.ToArray());
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (TryModSwitch(selected, out var key, out var enabled))
                    {
                        if (key == "loading")
                        {
                            library.SetLoadingPaused(!enabled);
                            message = enabled ? "Mod loading will resume at next launch." : "Mod loading is paused.";
                            continue;
                        }
                        if (!installed.Any(item => item.Key == key))
                            throw new InvalidDataException("The selected package is unavailable.");
                        var updated = library.SetEnabled(key, enabled);
                        message = $"{updated.DisplayLabel} {(enabled ? "enabled" : "disabled")}.";
                    }
                    else message = (await EditInstalledModsAsync(library, installed, selected, ct)).Message;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    HostDiagnostics.Error("update installed mods", error);
                    message = "Could not change this mod. Check the launcher log.";
                }
            }
        }) ? 0 : -1;

    static bool TryModSwitch(string selection, out string key, out bool enabled)
    {
        enabled = selection.StartsWith("enable:", StringComparison.Ordinal);
        var disabled = selection.StartsWith("disable:", StringComparison.Ordinal);
        key = enabled || disabled ? selection[(selection.IndexOf(':') + 1)..] : "";
        return enabled || disabled;
    }

    static async Task<State> EditInstalledModsAsync(ModLibrary library, IReadOnlyList<InstalledMod> installed,
        string selected, CancellationToken ct)
    {
        if (selected == "presets") return await BrowseModPresetsAsync(library, ct);
        if (selected == "groups")
        {
            var groups = installed.Select(mod => mod.Group).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (groups.Length == 0) return new("idle", "Install a mod package to create groups.");
            var group = await Ask("mod-groups", "Mod groups", ct, groups.Select((item, index) =>
                new Choice(index.ToString(CultureInfo.InvariantCulture), item ?? "Ungrouped", "")).ToArray());
            if (!int.TryParse(group, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= groups.Length)
                throw new InvalidDataException("Invalid mod group.");
            installed = installed.Where(mod => string.Equals(mod.Group, groups[index], StringComparison.OrdinalIgnoreCase)).ToArray();
            if (installed.Count == 0) return new("idle", "No installed packages match.");
            selected = await Ask("mod-matches", "Matching mod packages", ct,
                installed.Select(mod => ModChoice(mod) with { IsOn = null }).ToArray());
        }
        var mod = installed.SingleOrDefault(item => item.Key == selected)
            ?? throw new InvalidDataException("The selected mod is unavailable.");
        var action = await Ask("mod-action", mod.DisplayLabel, ct,
            [new("toggle", mod.Enabled ? "Disable package" : "Enable package", "Apply to the selected profile's mod directory"),
             new("modules", "Modules and dependencies", "Review versions and module status"),
             new("group", "Set group", mod.Group ?? "Ungrouped"),
             new("note", "Set note", mod.Note ?? "Use the package name"),
             new("remove", "Remove package", "Delete the files installed with this package")]);
        ct.ThrowIfCancellationRequested();
        if (action == "modules") return await BrowseModModulesAsync(library, mod, ct);
        if (action is "group" or "note")
        {
            var group = action == "group";
            var value = (await Ask(group ? "mod-group-name" : "mod-note",
                group ? "Enter a group name. Leave blank to ungroup." : "Enter a display note. Leave blank to use the package name.", ct)).Trim();
            if (value.Length > (group ? 64 : 96) || value.Any(char.IsControl)) return new("error", "Enter a shorter name without control characters.");
            ct.ThrowIfCancellationRequested();
            var updated = library.SetPresentation(mod.Key, group ? value : mod.Group, group ? mod.Note : value);
            return new("idle", $"Updated {updated.DisplayLabel}.");
        }
        if (action == "toggle")
        {
            library.SetEnabled(selected, !mod.Enabled);
            return new("idle", mod.Enabled ? "Mod package disabled." : "Mod package enabled.");
        }
        if (action != "remove") throw new InvalidDataException("Invalid mod action.");
        var confirmation = await Ask("remove-mod", "Remove this mod package?", ct,
            [new("keep", "Keep package", "Return to the launcher"), new("remove", "Remove package", mod.Label)]);
        if (confirmation != "remove") return new("idle", "Mod package kept.");
        ct.ThrowIfCancellationRequested();
        library.Remove(selected);
        return new("idle", "Mod package removed.");
    }

    static Choice ModChoice(InstalledMod mod)
    {
        var detail = $"{(mod.Enabled ? "Enabled" : "Disabled")} · {string.Join(", ", mod.ModuleIds)}";
        if (mod.Group is not null) detail += $" · {mod.Group}";
        if (mod.Note is not null) detail = $"{mod.Label}\n{detail}";
        return new(mod.Key, mod.DisplayLabel, detail, IsOn: mod.Enabled);
    }

    static async Task<State> BrowseModPresetsAsync(ModLibrary library, CancellationToken ct)
    {
        var presets = library.Presets();
        var choices = new List<Choice> { new("create", "Save current settings", "Create a preset for this mod folder") };
        choices.AddRange(presets.Select(preset => new Choice(preset.Id, preset.Name, $"{preset.Packages} packages")));
        var selected = await Ask("mod-presets", "Mod presets", ct, choices.ToArray());
        if (selected == "create")
        {
            if (library.List().Count == 0) return new("idle", "Install a mod to create a preset.");
            var name = (await Ask("mod-preset-name", "Name this mod preset", ct)).Trim();
            if (name.Length is < 1 or > 64 || name.Any(char.IsControl))
                return new("error", "Enter a preset name between 1 and 64 characters.");
            if (presets.Any(preset => preset.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return new("error", "A preset with that name already exists.");
            ct.ThrowIfCancellationRequested();
            return new("idle", $"Saved mod preset {library.CreatePreset(name).Name}.");
        }
        var preset = presets.SingleOrDefault(item => item.Id == selected) ?? throw new InvalidDataException("Invalid mod preset.");
        var action = await Ask("mod-preset-action", preset.Name, ct,
            [new("apply", "Apply preset", "Apply the saved settings to packages in this mod folder"),
             new("remove", "Remove preset", "Delete this configuration"),
             new("keep", "Keep current settings", "Return to the launcher")]);
        if (action == "apply")
        {
            Publish(new("mods", "Applying mod preset…"));
            library.ApplyPreset(selected, ct);
            return new("idle", $"Applied {preset.Name}.");
        }
        if (action == "remove")
        {
            var confirm = await Ask("mod-preset-remove", $"Remove {preset.Name}?", ct,
                [new("keep", "Keep preset", ""), new("remove", "Remove preset", "")]);
            if (confirm == "remove")
            {
                ct.ThrowIfCancellationRequested();
                library.DeletePreset(selected);
                return new("idle", "Mod preset removed.");
            }
        }
        return new("idle", "Mod settings kept.");
    }

    static async Task<State> BrowseModModulesAsync(ModLibrary library, InstalledMod package, CancellationToken ct)
    {
        while (true)
        {
            var modules = library.Modules(package.Key);
            if (modules.Count == 0) return new("idle", "Reimport this package to make module controls available.");
            var installed = library.EnabledModuleIds();
            var choices = modules.Select(item =>
            {
                var module = item.Module;
                var status = item.Enabled is null ? "Manifest unavailable" : item.Enabled == true ? "Enabled" : "Disabled";
                var missing = module.Dependencies.Count(dependency => !installed.Contains(dependency));
                if (missing != 0) status += $" · {missing} missing dependencies";
                return new Choice(module.Id, module.Id,
                    string.Join(" · ", new[] { status, module.Version, module.Author }.Where(value => value.Length != 0)), IsOn: item.Enabled);
            }).ToArray();
            var selected = await Ask("mod-modules", package.Label, ct,
                [.. choices, new("back-to-mods", "Back to installed mods", "")]);
            if (selected == "back-to-mods") return new("idle", "Changes apply the next time the game starts.");
            if (TryModSwitch(selected, out var moduleId, out var enabled))
            {
                ct.ThrowIfCancellationRequested();
                if (!modules.Any(item => item.Module.Id == moduleId && item.Enabled is not null))
                    throw new InvalidDataException("The selected module has no available manifest.");
                library.SetModuleEnabled(package.Key, moduleId, enabled);
                continue;
            }
            var selectedModule = modules.SingleOrDefault(item => item.Module.Id == selected)
                ?? throw new InvalidDataException("The selected mod module is unavailable.");
            var info = selectedModule.Module;
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(info.MinimumGameVersion)) lines.Add($"Minimum game version {info.MinimumGameVersion}");
            var dependencies = info.Dependencies.Select(dependency => installed.Contains(dependency) ? dependency : $"{dependency} (missing or disabled)");
            if (info.Dependencies.Length != 0) lines.Add(string.Join(", ", dependencies));
            if (selectedModule.Enabled is null) return new("error", "This mod module needs its original manifest. Reimport the package.");
            var action = await Ask("mod-module-toggle", info.Id, ct,
                [new("keep", "Keep current setting", "Return to the launcher"),
                 new("toggle", selectedModule.Enabled == true ? "Disable module" : "Enable module",
                     lines.Count == 0 ? "Applies the next time the game starts" : string.Join("\n", lines))]);
            if (action != "toggle") return new("idle", "Module settings kept.");
            ct.ThrowIfCancellationRequested();
            library.SetModuleEnabled(package.Key, selected, selectedModule.Enabled == false);
            return new("idle", selectedModule.Enabled == true ? "Mod module disabled." : "Mod module enabled.");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BrowseWorkshop() => Start("Steam Workshop", new("mods", "Opening Steam Workshop…"),
        BrowseWorkshopAsync) ? 0 : -1;

    // The embedded Workshop website hands over the item of a Subscribe button.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int InstallWorkshopItem(nint itemId)
    {
        if (WorkshopFiles.ParseId(Str(itemId)) is not ulong id) return -2;
        return Start("Steam Workshop item", new("mods", "Reading Workshop item…"), async (_, ct) =>
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(2) };
            try { return await OpenWorkshopItemAsync(new WorkshopFiles(http), id, ct); }
            catch (Exception error) when (error is InvalidDataException or IOException or HttpRequestException or
                TimeoutException or UnauthorizedAccessException or NotSupportedException or BadImageFormatException or JsonException)
            {
                HostDiagnostics.Error($"Workshop item {id}", error);
                return new("error", error is InvalidDataException ? WorkshopDataError(error) : "Steam could not complete this Workshop request. Try again.");
            }
        }) ? 0 : -1;
    }

    // Workshop items installed in the active profile, as {"item id": "status"},
    // for the badges on the embedded Workshop website.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int CopyWorkshopInstallations(nint buffer, int capacity)
    {
        byte[] json;
        try
        {
            var installed = activeProfile is null ? new Dictionary<ulong, string>() : ActiveMods().WorkshopInstallations();
            json = JsonSerializer.SerializeToUtf8Bytes(installed.ToDictionary(
                pair => pair.Key.ToString(CultureInfo.InvariantCulture), pair => pair.Value));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            HostDiagnostics.Error("list installed Workshop items", error);
            json = "{}"u8.ToArray();
        }
        if (buffer == 0 || capacity <= json.Length) return -json.Length - 1;
        Marshal.Copy(json, 0, buffer, json.Length);
        Marshal.WriteByte(buffer, json.Length, 0);
        return json.Length;
    }

    static string? workshopSection;
    static readonly Choice[] WorkshopSections =
            [new("popular", "Popular", ""),
             new("latest", "New releases", "Browse recently published items"),
             new("updated", "Recent updates", "Browse recently updated items"),
             new("subscribed", "Most subscribed", "Public ranking by subscriber count"),
             new("mine", "My subscriptions", "Browse the mods you subscribe to on Steam"),
             new("search", "Search Workshop", "Enter a title, item ID, or link"),
             new("item", "Open item", "Enter an item ID or Steam Community link"),
             new("updates", "Installed items", "Check this profile for updates")];
    sealed class WorkshopSectionChanged(string section) : Exception
    {
        public string Section { get; } = section;
    }

    static async Task<State> BrowseWorkshopAsync(PayloadStore _, CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(2) };
        var workshop = new WorkshopFiles(http);
        var action = "popular";
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                lock (Sync) workshopSection = action;
                try
                {
                    State result;
                    try { result = await BrowseWorkshopSectionAsync(workshop, action, ct); }
                    catch (Exception error) when (error is InvalidDataException or IOException or HttpRequestException or
                        TimeoutException or UnauthorizedAccessException or NotSupportedException or BadImageFormatException or JsonException)
                    {
                        HostDiagnostics.Error($"Workshop {action}", error);
                        var detail = error is InvalidDataException ? WorkshopDataError(error) : "Steam could not complete this Workshop request. Try again.";
                        if (error is InvalidDataException) HostDiagnostics.Stage($"Workshop validation: {detail}");
                        result = new("error", detail);
                    }
                    await Ask("workshop-home", result.Message, ct, WorkshopSections);
                }
                catch (WorkshopSectionChanged change) { action = change.Section; }
            }
        }
        finally { lock (Sync) workshopSection = null; }
    }

    static async Task<State> BrowseWorkshopSectionAsync(WorkshopFiles workshop, string action, CancellationToken ct)
    {
        if (action == "mine")
        {
            await using var session = await OpenSteamAsync(ct);
            return await BrowseWorkshopPagesAsync(workshop, (page, token) => session.WorkshopSubscriptionsAsync(page, token),
                ct, session);
        }
        if (action == "updates") return await BrowseWorkshopUpdatesAsync(workshop, ct);
        if (action == "item")
        {
            var input = await Ask("workshop-id", "Enter a Workshop item ID or Steam Community link", ct);
            return WorkshopFiles.ParseId(input) is ulong id ? await OpenWorkshopItemAsync(workshop, id, ct) :
                new("error", "Enter a Steam Workshop item ID or link.");
        }
        var query = action == "search" ? (await Ask("workshop-query", "Search Slay the Spire 2 Workshop", ct)).Trim() : "";
        if (WorkshopFiles.ParseId(query) is ulong requested) return await OpenWorkshopItemAsync(workshop, requested, ct);
        var sort = action switch
        {
            "latest" => WorkshopSort.Latest,
            "updated" => WorkshopSort.Updated,
            "subscribed" => WorkshopSort.Subscribed,
            _ => WorkshopSort.Popular
        };
        var days = 7;
        if (action == "popular")
        {
            var range = await Ask("workshop-range", "Popular Workshop items", ct,
                [new("7", "Past week", ""), new("30", "Past 30 days", ""), new("90", "Past 3 months", ""),
                 new("180", "Past 6 months", ""), new("365", "Past year", ""), new("-1", "All time", "")]);
            if (!int.TryParse(range, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out days))
                return new("error", "Choose a Workshop time range.");
        }
        return await BrowseWorkshopPagesAsync(workshop, (page, token) => workshop.BrowseAsync(sort, page, query, days, token), ct);
    }

    static async Task<State> BrowseWorkshopPagesAsync(WorkshopFiles workshop, Func<int, CancellationToken, Task<WorkshopPage>> load,
        CancellationToken ct, SteamSession? session = null)
    {
        var page = 1;
        var title = session is null ? "Workshop" : "My subscriptions";
        WorkshopPage? results = null;
        string? feedback = null;
        while (true)
        {
            if (results is null || results.Index != page)
            {
                Publish(new("mods", session is null ? "Loading Steam Workshop…" : "Loading your Workshop subscriptions…"));
                try { results = await load(page, ct); }
                catch (Exception error) when (session is not null && error is IOException or TimeoutException)
                {
                    HostDiagnostics.Error("Workshop subscriptions", error);
                    return new("error", "Could not load your Workshop subscriptions. Try again.");
                }
            }
            var choices = new List<Choice>();
            if (feedback is not null) choices.Add(new("", feedback, ""));
            if (results.Index > 1) choices.Add(new("previous", "Previous page", ""));
            if (results.Index < results.Pages) choices.Add(new("next", "Next page", ""));
            var installed = ActiveMods().WorkshopInstallations();
            choices.AddRange(results.Items.Select(item => new Choice(item.Id.ToString(CultureInfo.InvariantCulture), item.Title, item.Summary,
                item.Thumbnail?.AbsoluteUri, installed.GetValueOrDefault(item.Id))));
            if (choices.Count == 0) return new("idle", session is null ? "Steam Workshop returned no matching items." :
                "You have no available Workshop subscriptions for Slay the Spire 2.");
            var selection = await Ask("workshop-page", $"{title} · Page {results.Index} of {Math.Max(1, results.Pages)}", ct, choices.ToArray());
            if (selection == "previous") { page = Math.Max(1, results.Index - 1); feedback = null; }
            else if (selection == "next") { page = checked(results.Index + 1); feedback = null; }
            else if (WorkshopFiles.ParseId(selection) is ulong selected && results.Items.Any(item => item.Id == selected))
            {
                try { feedback = (await OpenWorkshopItemAsync(workshop, selected, ct, session)).Message; }
                catch (Exception error) when (error is InvalidDataException or IOException or HttpRequestException or
                    TimeoutException or UnauthorizedAccessException or NotSupportedException or BadImageFormatException or JsonException or
                    System.Security.Cryptography.CryptographicException)
                {
                    HostDiagnostics.Error($"Workshop item {selected}", error);
                    feedback = error is InvalidDataException ? WorkshopDataError(error) : "Steam could not finish the Workshop installation. Try again.";
                    if (error is InvalidDataException) HostDiagnostics.Stage($"Workshop validation: {feedback}");
                }
            }
            else return new("idle", "Workshop browsing cancelled.");
        }
    }

    static string WorkshopDataError(Exception error) => new(error.Message.Where(character => !char.IsControl(character)).Take(240).ToArray());

    static async Task<State> OpenWorkshopItemAsync(WorkshopFiles workshop, ulong id, CancellationToken ct, SteamSession? session = null)
    {
        Publish(new("mods", "Reading Workshop item…"));
        var item = session is null ? await workshop.LookupAsync(id, ct) : (await session.WorkshopDetailsAsync(id, ct)).Item;
        return await InstallWorkshopItemAsync(workshop, item, null, ct, session);
    }

    static async Task<State> BrowseWorkshopUpdatesAsync(WorkshopFiles workshop, CancellationToken ct)
    {
        var library = ActiveMods();
        var installed = library.WorkshopInstallations();
        if (installed.Count == 0) return new("idle", "There are no Workshop items in this profile.");
        var receipts = library.List().Where(item => item.Workshop is not null).GroupBy(item => item.Workshop!.ItemId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.Enabled).First());
        Publish(new("mods", "Checking installed Workshop items…"));
        var remote = await workshop.LookupAsync(installed.Keys, ct);
        var choices = installed.Select(entry =>
        {
            var id = entry.Key;
            receipts.TryGetValue(id, out var package);
            remote.TryGetValue(id, out var listing);
            var detail = listing is null ? "Listing unavailable" : package?.Workshop is not { } origin ? "Local Workshop folder" :
                $"{origin.Branch} · {(listing.Updated > origin.Updated ? "Listing updated" : "Listing unchanged")}";
            return new Choice(id.ToString(CultureInfo.InvariantCulture),
                package?.DisplayLabel ?? listing?.Title ?? $"Workshop {id}", detail, Badge: entry.Value);
        }).ToArray();
        var selected = await Ask("workshop-updates", "Installed Workshop items", ct, choices);
        if (WorkshopFiles.ParseId(selected) is not ulong selectedId || !remote.TryGetValue(selectedId, out var item))
            return new("idle", "This Workshop item is unavailable.");
        return await InstallWorkshopItemAsync(workshop, item, receipts.GetValueOrDefault(selectedId)?.Workshop, ct);
    }

    static async Task<State> InstallWorkshopItemAsync(WorkshopFiles workshop, WorkshopItem item, WorkshopOrigin? previous,
        CancellationToken ct, SteamSession? session = null)
    {
        var choices = new List<Choice> { new("steampipe", "Install from Steam", "Use the branch of the current game installation") };
        if (ActiveMods().WorkshopInstallations().TryGetValue(item.Id, out var badge))
            choices.Insert(0, new("", "Active profile", "", Badge: badge));
        if (item.Download is not null && (previous is null || previous.Manifest is null))
            choices.Add(new("direct", "Import public download", $"Workshop item {item.Id}"));
        choices.Add(new("back", "Back to Workshop", ""));
        var action = await Ask("workshop-install", item.Title, ct, choices.ToArray());
        if (action == "steampipe") return await WorkshopSteamPipeAsync(item, previous?.Branch, ct, session);
        if (action != "direct" || item.Download is null) return new("idle", "Installation cancelled.");
        var staging = Directory.CreateTempSubdirectory("sts2-workshop-").FullName;
        try
        {
            var path = Path.Combine(staging, $"{item.Id}.archive");
            Publish(new("mods", "Downloading Workshop archive…"));
            await workshop.DownloadAsync(item, path, ct);
            return await ImportModAsync(ActiveMods(), path, ct, item.Title, new WorkshopOrigin(item.Id, "public", null, item.Updated));
        }
        finally { Directory.Delete(staging, recursive: true); }
    }

    static async Task<State> WorkshopSteamPipeAsync(WorkshopItem item, string? previousBranch, CancellationToken ct, SteamSession? session)
    {
        await using var openedSession = session is null ? await OpenSteamAsync(ct) : null;
        session ??= openedSession!;
        Publish(new("mods", "Reading available Workshop versions…"));
        var manifests = (await session.WorkshopManifestsAsync(item, ct)).ToList();
        if (manifests.Count == 0) return new("error", "Steam returned no accessible Workshop versions.");
        var installed = activeProfile?.PayloadId is null ? current : profileVersion;
        var branch = installed?.DepotId == Payload.WindowsDepot ? installed.Branch : previousBranch ?? "public";
        var recommended = WorkshopManifest.Recommended(manifests, branch);
        if (recommended is not null)
        {
            var choice = await Ask("workshop-branch", item.Title, ct,
                [new("install", $"Install for {branch}", recommended.Source),
                 new("versions", "Choose another version", "Review available Workshop manifests"), new("back", "Back to Workshop", "")]);
            if (choice == "back") return new("idle", "Installation cancelled.");
            if (choice == "install") return await InstallWorkshopVersionAsync(session, item, recommended, ct);
        }
        var choices = manifests.Select((manifest, index) => new Choice(index.ToString(CultureInfo.InvariantCulture),
            $"{manifest.Branch} · {manifest.Source}",
            manifest.MinimumBranch.Length == 0 && manifest.MaximumBranch.Length == 0 ? $"{manifest.Id}" :
                $"{manifest.Id} · {manifest.MinimumBranch} to {manifest.MaximumBranch}")).Append(new("back", "Back to Workshop", "")).ToArray();
        var selected = await Ask("workshop-manifest", item.Title, ct, choices);
        if (selected == "back") return new("idle", "Installation cancelled.");
        if (!int.TryParse(selected, NumberStyles.None, CultureInfo.InvariantCulture, out var selection) || selection >= manifests.Count)
            return new("error", "Choose an available Workshop version.");
        return await InstallWorkshopVersionAsync(session, item, manifests[selection], ct);
    }

    static async Task<State> InstallWorkshopVersionAsync(SteamSession session, WorkshopItem item, WorkshopManifest version, CancellationToken ct)
    {
        var library = ActiveMods();
        if (library.List().Any(mod => mod.Enabled && mod.Workshop is { } origin && origin.ItemId == item.Id &&
            origin.Manifest == version.Id && origin.Branch.Equals(version.Branch, StringComparison.OrdinalIgnoreCase) && PackageEnabled(library, mod)))
            return new("idle", $"{item.Title} is already installed.");
        if (!await InstallWorkshopDependenciesAsync(session, library, item, version.Branch, ct))
            return new("idle", "Workshop installation stopped before installing the selected item.");
        return await DownloadWorkshopItemAsync(session, library, item, version, ct);
    }

    static bool PackageEnabled(ModLibrary library, InstalledMod mod) => mod.Modules is null || library.Modules(mod.Key).All(module => module.Enabled == true);

    static async Task<bool> InstallWorkshopDependenciesAsync(SteamSession session, ModLibrary library, WorkshopItem item,
        string branch, CancellationToken ct)
    {
        var packages = library.List().Where(mod => mod.Enabled && PackageEnabled(library, mod)).ToArray();
        var installed = packages.Where(mod => mod.Workshop is { } origin &&
            (origin.Manifest is null || origin.Branch.Equals(branch, StringComparison.OrdinalIgnoreCase))).Select(mod => mod.Workshop!.ItemId).ToHashSet();
        var dependencies = new Dictionary<ulong, WorkshopItem>();
        IReadOnlyList<ulong> missing;
        try
        {
            Publish(new("mods", "Checking Workshop dependencies…"));
            missing = await WorkshopDependencyOrder.MissingAsync(item.Id, installed, async (id, token) =>
            {
                var details = await session.WorkshopDetailsAsync(id, token);
                dependencies[id] = details.Item;
                if (id != item.Id && packages.Any(package => package.Workshop is null &&
                    package.ModuleIds.Contains(details.Item.Title.Trim(), StringComparer.OrdinalIgnoreCase))) installed.Add(id);
                return details.Dependencies;
            }, ct);
        }
        catch (IOException error)
        {
            HostDiagnostics.Error("Workshop dependencies", error);
            return await Ask("workshop-dependency-error", "Steam did not return all dependency details.", ct,
                [new("cancel", "Back to Workshop", "Review the required items in Steam"),
                 new("one", "Install this item only", "Continue with the selected Workshop item")]) == "one";
        }
        if (missing.Count == 0) return true;
        var titles = string.Join(", ", missing.Select(id => dependencies[id].Title));
        var choice = await Ask("workshop-dependencies", $"{missing.Count} Workshop dependencies",
            ct, [new("cancel", "Back to Workshop", "Cancel installation"),
                 new("queue", "Install dependencies and item", titles),
                 new("one", "Install this item only", "Use any dependencies already on the iPad")]);
        if (choice != "queue") return choice == "one";
        foreach (var id in missing)
        {
            var dependency = dependencies[id];
            var manifests = await session.WorkshopManifestsAsync(dependency, ct);
            var target = WorkshopManifest.Recommended(manifests, branch);
            if (target is null) throw new InvalidDataException($"Steam did not return a manifest for Workshop dependency {id}.");
            await DownloadWorkshopItemAsync(session, library, dependency, target, ct);
            if (!library.List().Any(mod => mod.Enabled && mod.Workshop is { } origin && origin.ItemId == id &&
                origin.Branch.Equals(branch, StringComparison.OrdinalIgnoreCase))) return false;
        }
        return true;
    }

    static async Task<State> DownloadWorkshopItemAsync(SteamSession session, ModLibrary library, WorkshopItem item,
        WorkshopManifest version, CancellationToken ct)
    {
        var title = new string(item.Title.Where(character => !char.IsControl(character)).Take(128).ToArray());
        var progress = new DirectProgress<DownloadProgress>(value =>
            Publish(new("mods", $"Downloading {title}…", value.Completed, value.Total, value.BytesPerSecond,
                value.Remaining?.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture))));
        Publish(new("mods", "Requesting Workshop files from Steam…"));
        using var incoming = await library.PrepareDownloadAsync(item.Title,
            (stage, token) => session.DownloadWorkshopManifestAsync(version, stage, progress, token), ct,
            new WorkshopOrigin(item.Id, version.Branch, version.Id, item.Updated));
        return await InstallModAsync(library, incoming, ct);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BrowseNexus() => Start("Nexus Mods", new("mods", "Opening Nexus Mods…"), BrowseNexusAsync) ? 0 : -1;

    static async Task<State> BrowseNexusAsync(PayloadStore _, CancellationToken ct)
    {
        var key = NexusVault.Load();
        var actions = new List<Choice>();
        if (key is not null)
        {
            actions.Add(new("browse", "Browse or look up a mod", "Browse recent and trending mods or enter a mod page link"));
            actions.Add(new("authorized", "Use a Nexus download link", "Paste the link from a requested mod manager download"));
        }
        actions.Add(new("configure", key is null ? "Set API key" : "Replace API key", "Save a personal Nexus API key in Keychain"));
        if (key is not null) actions.Add(new("forget", "Forget API key", "Remove the saved Nexus key"));
        var action = await Ask("nexus-action", "Nexus Mods", ct, actions.ToArray());
        if (action == "forget")
            return NexusVault.Clear() == 0 ? new("idle", "Nexus API key removed.") : new("error", "Could not remove the Nexus API key.");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(2) };
        if (action == "configure")
        {
            key = (await Ask("nexus-key", "Enter your personal Nexus Mods API key", ct)).Trim();
            if (key.Length is 0 or > 2048 || key.Any(character => character <= ' ' || character > '~'))
                return new("error", "Enter a valid Nexus API key.");
            Publish(new("mods", "Validating your Nexus API key…"));
            try { await new NexusMods(http, key).ValidateAsync(ct); }
            catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            { return new("error", "Nexus rejected this API key."); }
            NexusVault.Save(key);
            return new("idle", "Nexus API key saved. Open Nexus Mods to browse or import a download link.");
        }
        if (key is null) return new("error", "Set your Nexus Mods API key first.");
        var nexus = new NexusMods(http, key);
        NexusMod mod;
        NexusModFile file;
        NexusDownloadToken? authorization = null;
        if (action == "authorized")
        {
            authorization = NexusMods.ParseNxm(await Ask("nexus-link", "Paste your authorized nxm download link", ct));
            if (authorization is null) return new("error", "Enter an authorized Slay the Spire 2 Nexus download link.");
            Publish(new("mods", "Reading Nexus file details…"));
            mod = await nexus.LookupAsync(authorization.ModId, ct);
            file = (await nexus.FilesAsync(mod.Id, ct)).SingleOrDefault(item => item.Id == authorization.FileId)
                ?? throw new InvalidDataException("Nexus no longer lists this file.");
        }
        else if (action == "browse")
        {
            var query = (await Ask("nexus-query", "Enter a mod name, ID, or page link. Leave blank to browse recent and trending mods.", ct)).Trim();
            Publish(new("mods", "Reading Nexus Mods catalog…"));
            var matches = await nexus.SearchAsync(query, ct);
            if (matches.Count == 0) return new("idle", "No recent or trending mods match. Look up a mod by its page link to search the full catalog.");
            var selected = await Ask("nexus-mod", "Choose a Nexus mod", ct,
                matches.Select(item => new Choice(item.Id.ToString(CultureInfo.InvariantCulture), item.Name, item.Summary)).ToArray());
            mod = matches.Single(item => item.Id.ToString(CultureInfo.InvariantCulture) == selected);
            Publish(new("mods", "Reading Nexus file details…"));
            var files = await nexus.FilesAsync(mod.Id, ct);
            if (files.Count == 0) return new("idle", "Nexus has no files for this mod.");
            var selectedFile = await Ask("nexus-file", mod.Name, ct,
                files.Select(item => new Choice(item.Id.ToString(CultureInfo.InvariantCulture), item.Name, item.Version)).ToArray());
            file = files.Single(item => item.Id.ToString(CultureInfo.InvariantCulture) == selectedFile);
        }
        else return new("error", "Choose a Nexus action.");

        var confirmation = await Ask("nexus-install", "Download and import this Nexus file?", ct,
            [new("cancel", "Cancel", "Return to the launcher"), new("install", mod.Name, file.Name)]);
        if (confirmation != "install") return new("idle", "Nexus import cancelled.");
        var staging = Directory.CreateTempSubdirectory("sts2-nexus-").FullName;
        try
        {
            var path = Path.Combine(staging, $"{file.Id}.archive");
            Publish(new("mods", "Downloading Nexus archive…"));
            try { await nexus.DownloadAsync(mod.Id, file.Id, authorization, path, ct); }
            catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.Forbidden)
            { return new("error", "Nexus denied the request. Open the mod page and request a mod manager download link."); }
            return await ImportModAsync(ActiveMods(), path, ct, mod.Name);
        }
        finally { Directory.Delete(staging, recursive: true); }
    }

    static bool Start(string operation, State pending, Func<PayloadStore, CancellationToken, Task<State>> run)
    {
        CancellationTokenSource cts;
        PayloadStore payloads;
        lock (Sync)
        {
            if (active is not null || store is null || state.Stage == "ready") return false;
            payloads = store;
            active = cts = new();
            state = pending;
        }
        HostDiagnostics.Stage(pending.Stage);
        _ = Task.Run(async () =>
        {
            State result;
            try { result = await run(payloads, cts.Token); }
            catch (OperationCanceledException) { result = new("idle", "Operation cancelled."); }
            catch (InsufficientStorageException error)
            {
                const double MiB = 1024.0 * 1024;
                result = new("error", $"This operation needs {Math.Ceiling(error.RequiredBytes / MiB):N0} MiB of free space. {Math.Floor(error.AvailableBytes / MiB):N0} MiB is available.");
            }
            catch (InvalidDataException error) when (operation == "Steam Workshop")
            {
                HostDiagnostics.Error(operation, error);
                var detail = WorkshopDataError(error);
                HostDiagnostics.Stage($"Workshop validation: {detail}");
                result = new("error", detail);
            }
            catch (NotSupportedException) when (operation is "Archive import" or "Mod import" or "Steam Workshop" or "Nexus Mods")
            {
                result = new("error", "Choose a ZIP, 7z, RAR, or supported TAR archive.");
            }
            catch (Exception error)
            {
                HostDiagnostics.Error(operation, error);
                result = new("error", $"{operation} failed ({error.GetType().Name}).");
            }
            lock (Sync)
            {
                active = null;
                prompt = null;
                state = result;
            }
            cts.Dispose();
            HostDiagnostics.Stage(result.Stage);
        });
        return true;
    }

    static async Task<string> Ask(string kind, string message, CancellationToken ct, Choice[]? choices = null)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Sync)
        {
            prompt = tcs;
            state = new("prompt", message, Prompt: kind, Choices: choices, PromptId: ++promptId);
        }
        try
        {
            var value = await tcs.Task.WaitAsync(ct);
            const string categoryPrefix = "workshop-section:";
            if (kind.StartsWith("workshop-", StringComparison.Ordinal) && value.StartsWith(categoryPrefix, StringComparison.Ordinal) &&
                WorkshopSections.Any(section => section.Value == value[categoryPrefix.Length..]))
                throw new WorkshopSectionChanged(value[categoryPrefix.Length..]);
            return value;
        }
        finally { lock (Sync) { if (prompt == tcs) prompt = null; } }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int Reply(nint input, long id)
    {
        lock (Sync) return id == promptId && prompt?.TrySetResult(Str(input)) == true ? 0 : -1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int SignInSteam() => Start("Steam sign-in", new("auth", "Opening Steam sign-in…"), async (_, ct) =>
    {
        await using var session = await OpenSteamAsync(ct);
        return new("idle", "Signed in to Steam.");
    }) ? 0 : -1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int ForgetSession()
    {
        lock (Sync)
        {
            if (active is not null) return -1;
            try
            {
                SteamVault.Clear();
                steamLogin = null;
                state = new("idle", "Signed out of Steam.");
                return 0;
            }
            catch (Exception error) { HostDiagnostics.Error("forget Steam login", error); return -2; }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int Cancel()
    {
        lock (Sync) { active?.Cancel(); return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int Prepare() => Start("Launch preparation", new("verify", "Verifying installation…"),
        (payloads, ct) => PrepareLaunchAsync(payloads, ct, safeMode: false)) ? 0 : -1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int PrepareSafe() => Start("Safe launch preparation", new("verify", "Preparing launch without mods…"),
        (payloads, ct) => PrepareLaunchAsync(payloads, ct, safeMode: true)) ? 0 : -1;

    static async Task<State> PrepareLaunchAsync(PayloadStore payloads, CancellationToken ct, bool safeMode)
    {
        if (NativeExtensionsAvailable() != 1) return new("error", "Play requires an extension-enabled launcher build.");
        if (activeProfile is null) return new("error", "Select a launch profile before starting the game.");
        var plan = LaunchPlan.Prepare(payloads, documents, ct, activeProfile.PayloadId);
        var paths = profiles!.EnsureDirectories(activeProfile);
        var modLibrary = new ModLibrary(paths.ModsDirectory);
        var mods = modLibrary.RuntimeDirectory(skipInstalled: safeMode);
        launchProfilePaths = paths with { ModsDirectory = mods, ModsPaused = mods != paths.ModsDirectory };
        launchHasEnabledMods = !launchProfilePaths.ModsPaused && modLibrary.EnabledModuleIds().Count != 0;
        Publish(new("verify", "Checking game runtime compatibility…"));
        var prepareTimer = System.Diagnostics.Stopwatch.StartNew();
        var support = Path.GetDirectoryName(payloads.Root)!;
        var adapter = RuntimeAdapterDirectory(payloads, plan.Receipt.PayloadId);
        Directory.CreateDirectory(adapter);
        bool checkSaves = activeProfile.IsolateSaves, checkMods = activeProfile.IsolateMods || launchProfilePaths.ModsPaused;
        string? issue = null;
        CachedAdapter(Path.Combine(adapter, $"compatibility-{checkSaves}-{checkMods}.ok"), [plan.GameAssembly], output =>
        {
            issue = Launcher.Adapters.GameCompatibilityAudit.FirstIssue(plan.GameAssembly, checkSaves, checkMods);
            if (issue is not null) return false;
            File.WriteAllText(output, "");
            return true;
        });
        if (issue is not null)
        {
            HostDiagnostics.Error("check game assembly compatibility", new NotSupportedException(issue));
            return new("error", issue);
        }
        var harmony = Path.Combine(plan.Assemblies, "0Harmony.dll");
        if (!File.Exists(harmony)) return new("error", "The selected installation is missing its Harmony runtime.");
        try
        {
            var jitSupport = Path.Combine(managed, "STS2JitSupport.dll");
            CachedAdapter(Path.Combine(adapter, "0Harmony.dll"), [harmony, jitSupport], output =>
            {
                Launcher.Adapters.Rewriter.Prepare("harmony", harmony, jitSupport, output);
                return true;
            });
        }
        catch (NotSupportedException error)
        {
            HostDiagnostics.Error("prepare Harmony", error);
            return new("error", "The selected game build uses a Harmony runtime that needs an iOS adapter.");
        }
        var godot = Path.Combine(plan.Assemblies, "GodotSharp.dll");
        var godotDiagnostics = Path.Combine(adapter, "GodotSharp.dll");
        var adaptedDiagnostics = File.Exists(godot) && CachedAdapter(godotDiagnostics, [godot],
            output => Launcher.Adapters.Rewriter.PrepareGodotDiagnostics(godot, output));
        if (!adaptedDiagnostics && File.Exists(godotDiagnostics)) File.Delete(godotDiagnostics);
        HostDiagnostics.Stage(adaptedDiagnostics ? "prepared Godot backtrace parameter guard" : "Godot backtrace guard unavailable");
        var gameAssembly = plan.GameAssembly;
        if (OperatingSystem.IsIOS())
        {
            var assetLoadingAdapter = Path.Combine(adapter, Path.GetFileName(plan.GameAssembly));
            try
            {
                if (CachedAdapter(assetLoadingAdapter, [plan.GameAssembly],
                    output => Launcher.Adapters.Rewriter.PrepareGameAssetLoading(plan.GameAssembly, output)))
                {
                    gameAssembly = assetLoadingAdapter;
                    HostDiagnostics.Stage("limited game background asset loads to six in flight");
                }
                else HostDiagnostics.Stage("game asset loader version uses its original request limit");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
            {
                HostDiagnostics.Error("prepare game asset loading limit", error);
            }
            if (gameAssembly == plan.GameAssembly && File.Exists(assetLoadingAdapter)) File.Delete(assetLoadingAdapter);
        }
        HostDiagnostics.Stage($"prepared game runtime adapters in {prepareTimer.ElapsedMilliseconds} ms");
        launchOptions = OptionsStore(payloads).Load();
        GameMemory.RaiseProcessLimit(safeMode ? GameMemoryLimit.Standard : launchOptions.MemoryLimit);
        launchSafeMode = safeMode;
        if (safeMode) launchOptions = new(RenderWarmup: false);
        GameWebDavSync? cloud = null;
        if (WebDavVault.Load() is { Automation: WebDavAutomationMode.PullBeforePlay or WebDavAutomationMode.SyncBeforePlay or
            WebDavAutomationMode.SyncInBackground } webDav)
        {
            var profileKey = activeProfile.IsolateSaves ? activeProfile.Id : "shared";
            cloud = new GameWebDavSync(webDav, support, profileKey, profiles.SnapshotSaveDirectory(activeProfile));
            if (!await SyncBeforePlayAsync(cloud, ct))
                return new("idle", "Launch cancelled. Use WebDAV save sync to review the connection or conflicts.");
        }
        var launchPack = plan.Pack;
        if (!safeMode && launchOptions.OptimizeTextures && OperatingSystem.IsIOS())
        {
            try
            {
                using var encoder = new IosTextureEncoder();
                int converted = 0;
                launchPack = PckTextureOptimizer.Prepare(plan.Pack, adapter, plan.Receipt.PckSha256,
                    (source, destination) => CopyLaunchPack(source, destination, ct), encoder.Convert,
                    (done, total, optimized) =>
                    {
                        converted = optimized;
                        Publish(new("textures", $"Optimizing textures for iPad… {done:N0} of {total:N0}", done, total));
                    }, ct);
                if (launchPack != plan.Pack)
                    HostDiagnostics.Stage(converted == 0 ? "using cached iPad texture pack" : $"optimized {converted} game textures for iPad");
                if (encoder.KeptSummary is { Length: > 0 } kept)
                    HostDiagnostics.Stage($"textures kept in desktop formats: {kept}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                EntryPointNotFoundException or DllNotFoundException or InvalidOperationException)
            {
                HostDiagnostics.Error("prepare iPad textures; using installed pack", error);
            }
        }
        Publish(new("verify", "Preparing runtime files…"));

        // Work on a copy so the versioned installation stays verifiable.
        var pack = Path.Combine(documents, "StS2.pck");
        var temporary = pack + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            CopyLaunchPack(launchPack, temporary, ct);
            PckScripts.Add(temporary, plan.GameAssembly, ct);
            PckExtensions.Patch(temporary, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, pack, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        var godotLog = Payload.SafePath(documents, "LauncherLogs/godot.log");
        Directory.CreateDirectory(Path.GetDirectoryName(godotLog)!);
        if (File.Exists(godotLog)) File.Move(godotLog, Payload.SafePath(documents, "LauncherLogs/godot.log.previous"), overwrite: true);
        assemblyRoot = plan.Assemblies;
        adapterRoot = adapter;
        cloud?.GameStarting();
        gameWebDav = cloud;
        if (adaptedDiagnostics) AssemblyLoadContext.Default.LoadFromAssemblyPath(godotDiagnostics);
        loadedGame = AssemblyLoadContext.Default.LoadFromAssemblyPath(gameAssembly);
        releaseInfo = Path.Combine(Path.GetDirectoryName(plan.Pack)!, "release_info.json");
        HostDiagnostics.Stage($"launch prepared: mods {(launchProfilePaths.ModsPaused ? "paused" : "normal")}, " +
            $"preload {(launchOptions.RenderWarmup ? "enabled" : "off")}");
        return new("ready", "Game verified. Starting Godot…");
    }

    // The adapters depend only on their inputs and this launcher build. Reuse them
    // when neither changed instead of rewriting the assemblies on every launch.
    static readonly string AdapterBuild = typeof(Entry).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    static bool CachedAdapter(string output, string[] inputs, Func<string, bool> prepare)
    {
        var stampPath = output + ".stamp";
        var stamp = string.Join("|", inputs.Select(input =>
        {
            var info = new FileInfo(input);
            return $"{Path.GetFileName(input)}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }).Prepend(AdapterBuild));
        try
        {
            if (File.Exists(output) && File.Exists(stampPath) && File.ReadAllText(stampPath) == stamp) return true;
        }
        catch (IOException) { }
        File.Delete(stampPath);
        if (!prepare(output)) return false;
        File.WriteAllText(stampPath, stamp);
        return true;
    }

    static void CopyLaunchPack(string source, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (NativeClone(source, destination, 0) == 0) return;
        PayloadStorage.EnsureCapacity(Path.GetDirectoryName(destination)!, new FileInfo(source).Length);
        LaunchCopy.Copy(source, destination, ct);
    }

    static async Task<bool> SyncBeforePlayAsync(GameWebDavSync cloud, CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            await cloud.BeforePlayAsync(upload =>
            {
                Publish(new("webdav", upload ? "Uploading the previous session’s saves…" : "Checking WebDAV for new saves…"));
            }, deadline.Token);
            return true;
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is IOException or HttpRequestException or ArgumentException or InvalidDataException or OperationCanceledException)
        {
            HostDiagnostics.Error("automatic WebDAV sync", error);
            var message = error is SaveSyncConflictException conflict
                ? $"{conflict.Count} save files have conflicting changes."
                : "The automatic WebDAV sync did not complete.";
            var action = await Ask("webdav-beforeready", message, ct,
                [new("cancel", "Return to launcher", "Review the connection and conflicts under Saves"),
                 new("play", "Play with iPad saves", "Continue using the save files currently on this device")]);
            return action == "play";
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int BeginGameBackgroundSync() => gameWebDav?.StartBackground() == true ? 0 : -1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int GameBackgroundSyncActive() => gameWebDav?.BackgroundActive == true ? 1 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int CancelGameBackgroundSync()
    {
        gameWebDav?.CancelBackground();
        return 0;
    }

    [DllImport("__Internal", EntryPoint = "sts2_extensions_available")]
    static extern int NativeExtensionsAvailable();

    [DllImport("libSystem.B.dylib", EntryPoint = "clonefile", SetLastError = true)]
    static extern int NativeClone([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string target, int flags);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int StartGameHooks()
    {
        try
        {
            HostDiagnostics.Stage("install game compatibility hooks");
            GameCompatibility.Apply(loadedGame ?? throw new InvalidOperationException(),
                activeProfile ?? throw new InvalidOperationException(), launchProfilePaths ?? throw new InvalidOperationException(),
                releaseInfo ?? throw new InvalidOperationException(), launchHasEnabledMods);
            GameRenderWarmup.CatalogDirectory = adapterRoot;
            GameCompatibility.ApplyLaunchOptions(launchOptions, loadedGame!, launchSafeMode);
            HostDiagnostics.Stage("game compatibility hooks installed");
            return 0;
        }
        catch (Exception error)
        {
            HostDiagnostics.Error("game compatibility startup",
                error is TargetInvocationException { InnerException: { } cause } ? cause : error);
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int SendGameKey(nint name, int modifiers)
    {
        try { return GameKeyboard.Send(Str(name), modifiers) ? 0 : -1; }
        catch (Exception error) { HostDiagnostics.Error("queue game keyboard event", error); return -1; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int ReleaseGameKeys()
    {
        GameKeyboard.Reset();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int ReportGameMemoryWarning()
    {
        GameMemory.Log("iPadOS sent the game a memory warning");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int PrepareGameShutdown()
    {
        GameSession.End();
        GameKeyboard.Detach();
        GameRenderWarmup.EndSession();
        HostDiagnostics.Stage("closing game engine");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int GameDidQuit()
    {
        loadedGame = null;
        launchProfilePaths = null;
        assemblyRoot = adapterRoot = releaseInfo = null;
        HostDiagnostics.Stage("game engine closed");
        Publish(new("idle", "Game closed. You can change mods, saves, and settings here."));
        return 0;
    }

    sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    sealed class Guard(CancellationToken ct) : IAuthenticator
    {
        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) => Ask("code",
            previousCodeWasIncorrect ? "Incorrect Steam Guard code" : "Steam Guard mobile code", ct);

        public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) => Ask("code",
            previousCodeWasIncorrect ? "Incorrect email code" : "Steam Guard email code", ct);

        public async Task<bool> AcceptDeviceConfirmationAsync()
        {
            if (await Ask("confirm", "Approve in the Steam app or enter a code.", ct) != "approve") return false;
            Publish(new("auth", "Waiting for Steam Guard approval…"));
            return true;
        }
    }
}
