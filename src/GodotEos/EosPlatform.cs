using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Epic.OnlineServices;
using Epic.OnlineServices.Auth;
using Epic.OnlineServices.Connect;
using Epic.OnlineServices.Logging;
using Epic.OnlineServices.Platform;
using ConnectCredentials = Epic.OnlineServices.Connect.Credentials;
using ConnectLoginCallbackInfo = Epic.OnlineServices.Connect.LoginCallbackInfo;
using ConnectLoginOptions = Epic.OnlineServices.Connect.LoginOptions;
using AuthCredentials = Epic.OnlineServices.Auth.Credentials;
using AuthLoginOptions = Epic.OnlineServices.Auth.LoginOptions;

namespace GodotEos;

/// <summary>How the platform starts.</summary>
public sealed class EosPlatformOptions
{
    public string ProductName = "Game";
    public string ProductVersion = "1";

    /// <summary>Where the SDK keeps its cache: a folder of the game's own (in Godot, user://eos globalized).</summary>
    public string CacheDirectory = Path.Combine(Path.GetTempPath(), "eos-cache");

    /// <summary>The SDK's detailed log, not only its warnings.</summary>
    public bool VerboseLog;

    /// <summary>
    /// The Epic overlay (social overlay, and the Account Portal on Windows). Off by default; turn it on for
    /// <see cref="EosPlatform.SignInWithEpicAccountAsync"/> on Windows.
    /// </summary>
    public bool Overlay;
}

/// <summary>
/// How <see cref="EosPlatform.SignInWithEpicAccountAsync"/> asks for the Epic account. By default the login remembered
/// from an earlier run, else Epic's Account Portal (the player logs in there).
/// </summary>
public sealed class EpicAccountLogin
{
    /// <summary>For testing: the Developer Authentication Tool's address (e.g. <c>localhost:6547</c>).</summary>
    public string? DeveloperHost;

    /// <summary>For testing: the credential name the account was given in the Developer Authentication Tool.</summary>
    public string? DeveloperCredential;

    internal bool IsDeveloper => !string.IsNullOrEmpty(DeveloperHost) && !string.IsNullOrEmpty(DeveloperCredential);
}

/// <summary>
/// The Epic Online Services platform, run on a thread of its own: every SDK call happens there, and the game's side gets
/// tasks back. It signs the player in with a device account (no Epic account needed) or, opt-in, with an Epic account,
/// and keeps the sign-in alive: it lasts an hour, and the platform signs in again before it runs out, retrying a few
/// times over a few minutes.
/// <see cref="EosLobbies"/> and <see cref="EosP2P"/> work on top of it. Keep one for the whole run of the game: the SDK
/// is initialized once a process and never shut down (Epic's SDK can't start again after that).
/// </summary>
public sealed class EosPlatform : IDisposable
{
    private static readonly int[] RenewalDelays = { 0, 5, 15, 30, 60, 120 };
    private static int _resolverSet, _initialized;

    private readonly EosKeys _keys;
    private readonly EosPlatformOptions _options;
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile string? _failure;
    private volatile ProductUserId? _user;
    private volatile EpicAccountId? _epicAccount;
    private Task<string>? _signIn;
    private Task<bool>? _renewal;
    private string _name = "Player";
    private ulong _expiryNotice;

    // The SDK's thread only.
    private PlatformInterface? _platform;

    /// <summary>Diagnostics from the SDK and from here (raised on the SDK's thread).</summary>
    public event Action<string>? Log;

    /// <summary>The player signed in (raised on the SDK's thread, with the platform).</summary>
    internal event Action<PlatformInterface, ProductUserId>? SignedIn;

    /// <summary>Every turn of the SDK's thread, after the platform's tick.</summary>
    internal event Action<PlatformInterface, ProductUserId>? Ticked;

    /// <summary>Before the platform goes: last calls, e.g. leaving lobbies; the platform keeps ticking for a moment after.</summary>
    internal event Action<PlatformInterface, ProductUserId?>? Stopping;

    public EosPlatform(EosKeys keys, EosPlatformOptions? options = null)
    {
        _keys = keys;
        _options = options ?? new EosPlatformOptions();
        _thread = new Thread(Run) { IsBackground = true, Name = "Online services" };
        _thread.Start();
    }

    /// <summary>Why the platform can't be used, once that is known.</summary>
    public string? Failure => _failure;

    public bool IsSignedIn => _user is not null;

    /// <summary>The signed-in player's product user id, as text (what other players address this one by).</summary>
    public string? UserId => _user?.ToString();

    /// <summary>The player's display name, as signed in.</summary>
    public string DisplayName => _name;

    /// <summary>The Epic account's id, as text, when signed in with <see cref="SignInWithEpicAccountAsync"/>.</summary>
    public string? EpicAccountId => _epicAccount?.ToString();

    internal ProductUserId? User => _user;

    /// <summary>
    /// Signs in with this computer's device account, made the first time. <paramref name="newDevice"/> replaces it with a
    /// new one first: for testing several players on one computer (those already signed in stay signed in).
    /// </summary>
    public Task<string> SignInWithDeviceAsync(string displayName, bool newDevice = false)
    {
        lock (_work)
        {
            if (_signIn is { IsFaulted: false, IsCanceled: false })
                return _signIn;
            _name = displayName.Length > 32 ? displayName[..32] : displayName.Length == 0 ? "Player" : displayName;
            return _signIn = Run<string>((platform, done) => CreateDevice(platform, newDevice, done));
        }
    }

    /// <summary>
    /// Signs in with the player's Epic account: the one remembered from an earlier run on this computer, else through
    /// Epic's Account Portal (on Windows it needs <see cref="EosPlatformOptions.Overlay"/>), or with the Developer
    /// Authentication Tool when <paramref name="login"/> names it. Needs the product's Epic Account Services
    /// application with this client linked. The product user it gets is the account's, the same on every computer.
    /// </summary>
    public Task<string> SignInWithEpicAccountAsync(EpicAccountLogin? login = null)
    {
        lock (_work)
        {
            if (_signIn is { IsFaulted: false, IsCanceled: false })
                return _signIn;
            login ??= new EpicAccountLogin();
            return _signIn = Run<string>((platform, done) =>
            {
                if (login.IsDeveloper)
                    LoginEpic(platform, new AuthCredentials { Type = LoginCredentialType.Developer, Id = login.DeveloperHost, Token = login.DeveloperCredential }, null, done);
                else
                    LoginEpic(platform, new AuthCredentials { Type = LoginCredentialType.PersistentAuth },
                        () => LoginEpic(platform, new AuthCredentials { Type = LoginCredentialType.AccountPortal }, null, done), done);
            });
        }
    }

    /// <summary>Runs <paramref name="work"/> on the SDK's thread; it completes the task (the SDK answers by callbacks).</summary>
    internal Task<T> Run<T>(Action<PlatformInterface, TaskCompletionSource<T>> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            if (_platform is null)
                done.TrySetException(new InvalidOperationException(_failure ?? "Online services aren't running."));
            else
            {
                try { work(_platform, done); }
                catch (Exception e) { done.TrySetException(e); }
            }
        });
        return done.Task;
    }

    /// <summary>Runs <paramref name="work"/> on the SDK's thread, if the platform is up.</summary>
    internal void Post(Action<PlatformInterface> work) => _work.Enqueue(() =>
    {
        if (_platform is not null)
            work(_platform);
    });

    internal void Say(string what) => Log?.Invoke(what);

    /// <summary>A call whose answer stopping should wait for (leaving a lobby): begun, and answered.</summary>
    internal void Begin() => Interlocked.Increment(ref _pending);

    internal void Answered() => Interlocked.Decrement(ref _pending);

    private int _pending;

    internal static void Fail<T>(TaskCompletionSource<T> done, string what, Result result) =>
        done.TrySetException(new EosException($"Online services failed {what}: {result}.", result));

    /// <summary>Signs in again with the same device account (the SDK reports the sign-in running out, or a call found it expired).</summary>
    internal Task<bool> SignInAgainAsync()
    {
        lock (_work)
        {
            if (_renewal is { IsCompleted: false } running)
                return running;
            return _renewal = RenewAsync();
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (Thread.CurrentThread != _thread)
            _thread.Join(TimeSpan.FromSeconds(3));
    }

    // ------------------------------------------------------------------ the SDK's thread

    private void Run()
    {
        try { Start(); }
        catch (Exception e) { _failure = $"Online services couldn't start: {e.Message}"; }
        while (!_stop)
        {
            while (_work.TryDequeue(out var work))
                work();
            if (_platform is not null)
            {
                _platform.Tick();
                if (_user is { } user)
                    Ticked?.Invoke(_platform, user);
            }
            Thread.Sleep(_work.IsEmpty ? 4 : 0);
        }
        Stop();
    }

    /// <summary>
    /// The SDK's native library sits next to its assembly (copied there by the build and the export); under Godot the
    /// runtime doesn't look there by itself.
    /// </summary>
    private static void FindNativeLibrary()
    {
        if (Interlocked.Exchange(ref _resolverSet, 1) == 1)
            return;
        NativeLibrary.SetDllImportResolver(typeof(Common).Assembly, (name, assembly, path) =>
        {
            if (!name.Contains("EOSSDK"))
                return IntPtr.Zero;
            var places = new[] { Path.GetDirectoryName(assembly.Location), AppContext.BaseDirectory, Path.GetDirectoryName(Environment.ProcessPath) };
            foreach (var place in places.Where(p => !string.IsNullOrEmpty(p)))
            {
                string file = Path.Combine(place!, name);
                foreach (string candidate in new[] { file, file + ".so", file + ".dll" })
                    if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                        return handle;
            }
            return IntPtr.Zero;
        });
    }

    private void Start()
    {
        if (!_keys.IsComplete)
            throw new InvalidOperationException("the product's keys are missing");
        FindNativeLibrary();
        if (Interlocked.Exchange(ref _initialized, 1) == 0)
        {
            // Once a process: the SDK can't be initialized again after shutting down, so it never shuts down (the
            // process's end takes it)
            // Both must be there (the SDK says InvalidParameters for an empty one)
            var init = new InitializeOptions
            {
                ProductName = string.IsNullOrEmpty(_options.ProductName) ? "Game" : _options.ProductName,
                ProductVersion = string.IsNullOrEmpty(_options.ProductVersion) ? "1" : _options.ProductVersion,
            };
            var result = PlatformInterface.Initialize(ref init);
            if (result != Result.Success && result != Result.AlreadyConfigured)
                throw new InvalidOperationException(result.ToString());
        }
        // After initializing: before it, the SDK takes no log settings
        var logged = LoggingInterface.SetCallback((ref LogMessage message) => Log?.Invoke($"EOS {message.Category}: {message.Message}"));
        LoggingInterface.SetLogLevel(LogCategory.AllCategories, _options.VerboseLog ? LogLevel.Verbose : LogLevel.Warning);
        if (logged != Result.Success)
            Log?.Invoke($"Online services: no SDK log ({logged})");
        Directory.CreateDirectory(_options.CacheDirectory);
        var options = new Options
        {
            ProductId = _keys.ProductId,
            SandboxId = _keys.SandboxId,
            DeploymentId = _keys.DeploymentId,
            ClientCredentials = new ClientCredentials { ClientId = _keys.ClientId, ClientSecret = _keys.ClientSecret },
            IsServer = false,
            CacheDirectory = _options.CacheDirectory,
            Flags = _options.Overlay ? PlatformFlags.None : PlatformFlags.DisableOverlay,
        };
        if (_keys.EncryptionKey.Length == 64)
            options.EncryptionKey = _keys.EncryptionKey;
        _platform = PlatformInterface.Create(ref options)
            ?? throw new InvalidOperationException("the platform couldn't be created (check the product's keys)");
    }

    private void Stop()
    {
        if (_platform is null)
            return;
        try { Stopping?.Invoke(_platform, _user); }
        catch (Exception e) { Log?.Invoke($"Online services, stopping: {e.Message}"); }
        // Let the last calls go out (leaving lobbies, closing connections): a moment, and up to 3 s for answers awaited
        for (int i = 0; i < 300 && (i < 20 || _pending > 0); i++)
        {
            while (_work.TryDequeue(out var work))
                work();
            _platform.Tick();
            Thread.Sleep(10);
        }
        if (_expiryNotice != 0)
            _platform.GetConnectInterface().RemoveNotifyAuthExpiration(_expiryNotice);
        _platform.Release();
        _platform = null;
        _user = null;
    }

    // ------------------------------------------------------------------ signing in

    private void CreateDevice(PlatformInterface platform, bool replace, TaskCompletionSource<string> done)
    {
        var connect = platform.GetConnectInterface();
        if (replace)
        {
            var delete = new DeleteDeviceIdOptions();
            connect.DeleteDeviceId(ref delete, null, (ref DeleteDeviceIdCallbackInfo _) => CreateDevice(platform, false, done));
            return;
        }
        var create = new CreateDeviceIdOptions { DeviceModel = Environment.MachineName };
        connect.CreateDeviceId(ref create, null, (ref CreateDeviceIdCallbackInfo info) =>
        {
            if (info.ResultCode is Result.Success or Result.DuplicateNotAllowed)
                Login(platform, done);
            else
                Fail(done, "making the device account", info.ResultCode);
        });
    }

    /// <summary>
    /// Logs in to Epic Account Services; <paramref name="fallback"/> (if any) runs when that fails. The remembered login
    /// is forgotten once it fails, as Epic asks, so the fallback's login is the one remembered next.
    /// </summary>
    private void LoginEpic(PlatformInterface platform, AuthCredentials credentials, Action? fallback, TaskCompletionSource<string> done)
    {
        var auth = platform.GetAuthInterface();
        var login = new AuthLoginOptions { Credentials = credentials, ScopeFlags = AuthScopeFlags.BasicProfile };
        auth.Login(ref login, null, (ref Epic.OnlineServices.Auth.LoginCallbackInfo info) =>
        {
            if (info.ResultCode == Result.Success)
            {
                _epicAccount = info.LocalUserId;
                Login(platform, done);
            }
            else if (fallback != null)
            {
                Log?.Invoke($"Online services: no remembered Epic login ({info.ResultCode}); asking the player.");
                var forget = new DeletePersistentAuthOptions();
                auth.DeletePersistentAuth(ref forget, null, (ref DeletePersistentAuthCallbackInfo _) => fallback());
            }
            else
                Fail(done, "logging in to the Epic account", info.ResultCode);
        });
    }

    /// <summary>The player's credentials for Connect: the device account's, or a fresh id token of the Epic account.</summary>
    private ConnectCredentials? ConnectCredentialsFor(PlatformInterface platform)
    {
        if (_epicAccount is not { } account)
            return new ConnectCredentials { Type = ExternalCredentialType.DeviceidAccessToken, Token = null };
        var copy = new Epic.OnlineServices.Auth.CopyIdTokenOptions { AccountId = account };
        if (platform.GetAuthInterface().CopyIdToken(ref copy, out var token) != Result.Success || token is null)
            return null;
        return new ConnectCredentials { Type = ExternalCredentialType.EpicIdToken, Token = token.Value.JsonWebToken };
    }

    private void Login(PlatformInterface platform, TaskCompletionSource<string> done)
    {
        var connect = platform.GetConnectInterface();
        if (ConnectCredentialsFor(platform) is not { } credentials)
        {
            done.TrySetException(new EosException("Online services failed signing in: the Epic account has no id token.", Result.InvalidAuth));
            return;
        }
        var login = new ConnectLoginOptions
        {
            Credentials = credentials,
            // The display name is for device accounts only; an Epic account has its own.
            UserLoginInfo = _epicAccount is null ? new UserLoginInfo { DisplayName = _name } : null,
        };
        connect.Login(ref login, null, (ref ConnectLoginCallbackInfo info) =>
        {
            if (info.ResultCode == Result.Success)
                Done(platform, info.LocalUserId, done);
            else if (info.ResultCode == Result.InvalidUser)
            {
                // A device account the product hasn't seen: make its player.
                var create = new CreateUserOptions { ContinuanceToken = info.ContinuanceToken };
                connect.CreateUser(ref create, null, (ref CreateUserCallbackInfo created) =>
                {
                    if (created.ResultCode == Result.Success)
                        Done(platform, created.LocalUserId, done);
                    else
                        Fail(done, "making the player", created.ResultCode);
                });
            }
            else
                Fail(done, "signing in", info.ResultCode);
        });
    }

    private void Done(PlatformInterface platform, ProductUserId user, TaskCompletionSource<string> done)
    {
        bool first = _user is null;
        _user = user;
        if (_expiryNotice == 0)
        {
            var notify = new AddNotifyAuthExpirationOptions();
            _expiryNotice = platform.GetConnectInterface().AddNotifyAuthExpiration(ref notify, null,
                (ref AuthExpirationCallbackInfo info) => { _ = SignInAgainAsync(); });
        }
        if (first)
            SignedIn?.Invoke(platform, user);
        done.TrySetResult(user.ToString());
    }

    private async Task<bool> RenewAsync()
    {
        for (int attempt = 0; attempt < RenewalDelays.Length; attempt++)
        {
            if (RenewalDelays[attempt] > 0)
                await Task.Delay(TimeSpan.FromSeconds(RenewalDelays[attempt]));
            try
            {
                await Run<string>(Login);
                if (attempt > 0)
                    Log?.Invoke($"Online services: sign-in renewed (attempt {attempt + 1}).");
                Renewed?.Invoke();
                return true;
            }
            catch (Exception e)
            {
                Log?.Invoke($"Online services couldn't renew the sign-in (attempt {attempt + 1} of {RenewalDelays.Length}): {e.Message}");
            }
        }
        return false;
    }

    /// <summary>The sign-in was renewed (raised on the SDK's thread).</summary>
    internal event Action? Renewed;
}

/// <summary>An SDK call that failed, with the SDK's result.</summary>
public sealed class EosException : InvalidOperationException
{
    public Result Result { get; }

    public EosException(string message, Result result) : base(message) { Result = result; }
}
