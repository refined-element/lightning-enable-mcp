using System.Text.Json;
using LightningEnable.Mcp.Models;

namespace LightningEnable.Mcp.Services;

/// <summary>
/// Service for loading and managing user budget configuration.
/// Configuration is READ-ONLY at runtime - no tool can modify it.
/// </summary>
public interface IBudgetConfigurationService
{
    /// <summary>
    /// Gets the user's budget configuration.
    /// </summary>
    UserBudgetConfiguration Configuration { get; }

    /// <summary>
    /// Gets the path to the configuration file.
    /// </summary>
    string ConfigFilePath { get; }

    /// <summary>
    /// Whether the configuration was loaded from an existing file.
    /// </summary>
    bool ConfigFileExists { get; }

    /// <summary>
    /// Reloads configuration from disk.
    /// </summary>
    void Reload();
}

/// <summary>
/// Loads budget configuration from ~/.lightning-enable/config.json.
/// This file is user-editable but NOT modifiable by AI agents.
/// </summary>
public class BudgetConfigurationService : IBudgetConfigurationService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Env var that sets <c>limits.maxPerPaymentSats</c>, overriding the file.</summary>
    public const string MaxPerPaymentSatsEnvVar = "LIGHTNING_ENABLE_MAX_PER_PAYMENT_SATS";

    /// <summary>Env var that sets <c>limits.maxPerSessionSats</c>, overriding the file.</summary>
    public const string MaxPerSessionSatsEnvVar = "LIGHTNING_ENABLE_MAX_PER_SESSION_SATS";

    /// <summary>Env var that sets <c>limits.autoApproveSats</c>, overriding the file.</summary>
    public const string AutoApproveSatsEnvVar = "LIGHTNING_ENABLE_AUTO_APPROVE_SATS";

    private readonly string _configDirectory;
    private readonly string _configFilePath;
    private UserBudgetConfiguration _configuration;
    private bool _configFileExists;
    private readonly Action<string> _warn = Console.Error.WriteLine;
    private UserBudgetConfiguration? _lastGood;

    public BudgetConfigurationService()
    {
        // Determine config directory based on platform
        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _configDirectory = Path.Combine(homeDir, ".lightning-enable");
        _configFilePath = Path.Combine(_configDirectory, "config.json");

        _configuration = LoadConfiguration();
    }

    // Test-only: an explicit config path, so a test never reads or writes the real home dir.
    internal BudgetConfigurationService(string configFilePath, Action<string>? warn = null)
    {
        _warn = warn ?? Console.Error.WriteLine;
        _configFilePath = configFilePath;
        _configDirectory = Path.GetDirectoryName(configFilePath) ?? string.Empty;

        _configuration = LoadConfiguration();
    }

    public UserBudgetConfiguration Configuration => _configuration;
    public string ConfigFilePath => _configFilePath;
    public bool ConfigFileExists => _configFileExists;

    public void Reload()
    {
        // Round 5: a reload that cannot produce a configuration keeps the LAST GOOD one whole
        // (limits in sats and USD, tiers, first-payment approval, confirmation settings, the
        // wallet section and the API key). The defaults would drop a sats budget (and with no
        // price feed refuse every payment) or loosen a limit the operator set, so they apply
        // only when nothing was ever loaded.
        if (_lastGood is null)
        {
            _configuration = LoadConfiguration();
            return;
        }

        // One read: what was parsed is what is used (no second read that could fail).
        if (TryReadConfiguration(out var config, out var problem))
        {
            _configFileExists = true;
            _configuration = Accept(config!);
            return;
        }

        _warn($"[Lightning Enable] Warning: could not reload {_configFilePath} ({problem}); "
              + "keeping the limits and settings loaded before. Fix the file; nothing was loosened.");
    }

    /// <summary>
    /// Reads and validates the file without any fallback. <paramref name="problem"/> names
    /// what went wrong (an exception type or "file not found"), never the file's contents.
    /// </summary>
    private bool TryReadConfiguration(out UserBudgetConfiguration? config, out string problem)
    {
        config = null;
        problem = "";
        try
        {
            if (!File.Exists(_configFilePath))
            {
                problem = "file not found";
                return false;
            }

            config = JsonSerializer.Deserialize<UserBudgetConfiguration>(File.ReadAllText(_configFilePath), JsonOptions);
            if (config is null)
            {
                problem = "the file holds no configuration object";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            config = null;
            problem = ex is JsonException ? "not valid JSON" : ex.GetType().Name;
            return false;
        }
    }

    private UserBudgetConfiguration Accept(UserBudgetConfiguration config)
    {
        ApplySatsLimitEnvOverrides(config);
        ValidateConfiguration(config);
        LogConfigLoaded(config);
        _lastGood = config;
        return config;
    }

    private UserBudgetConfiguration LoadConfiguration()
    {
        try
        {
            if (File.Exists(_configFilePath))
            {
                _configFileExists = true;
                if (TryReadConfiguration(out var config, out var problem))
                {
                    return Accept(config!);
                }

                _warn($"[Lightning Enable] Warning: Could not load config from {_configFilePath} ({problem}).");
                _warn("[Lightning Enable] Using default configuration.");
            }
            else
            {
                _configFileExists = false;
                CreateDefaultConfigFile();
            }
        }
        catch (Exception ex)
        {
            // Never the exception message: a JSON error can quote the file's text.
            _warn($"[Lightning Enable] Warning: Could not load config from {_configFilePath} ({ex.GetType().Name}).");
            _warn("[Lightning Enable] Using default configuration.");
        }

        var fallback = CreateDefaultConfiguration();
        ApplySatsLimitEnvOverrides(fallback);
        return fallback;
    }

    /// <summary>
    /// Lets the sats-limit env vars override the config file. Same precedence as the
    /// wallet credentials: environment beats file.
    ///
    /// An unusable value (non-numeric, zero, negative) is IGNORED with a warning rather
    /// than clearing the limit — a typo must never widen an operator's budget.
    /// </summary>
    private static void ApplySatsLimitEnvOverrides(UserBudgetConfiguration config)
    {
        var perPayment = ReadPositiveLongEnv(MaxPerPaymentSatsEnvVar);
        if (perPayment.HasValue)
        {
            config.Limits.MaxPerPaymentSats = perPayment.Value;
        }

        var perSession = ReadPositiveLongEnv(MaxPerSessionSatsEnvVar);
        if (perSession.HasValue)
        {
            config.Limits.MaxPerSessionSats = perSession.Value;
        }

        var autoApprove = ReadPositiveLongEnv(AutoApproveSatsEnvVar);
        if (autoApprove.HasValue)
        {
            config.Limits.AutoApproveSats = autoApprove.Value;
        }
    }

    private static long? ReadPositiveLongEnv(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("${", StringComparison.Ordinal))
        {
            return null;
        }

        if (!long.TryParse(raw.Trim(), out var parsed))
        {
            Console.Error.WriteLine(
                $"[Lightning Enable] Warning: ignoring non-numeric {name}='{raw}'.");
            return null;
        }

        if (parsed <= 0)
        {
            Console.Error.WriteLine(
                $"[Lightning Enable] Warning: ignoring non-positive {name}='{raw}'.");
            return null;
        }

        return parsed;
    }

    private void CreateDefaultConfigFile()
    {
        try
        {
            // Create directory if it doesn't exist
            if (!Directory.Exists(_configDirectory))
            {
                Directory.CreateDirectory(_configDirectory);
            }

            var defaultConfig = CreateDefaultConfiguration();
            var json = JsonSerializer.Serialize(defaultConfig, JsonOptions);

            // F-12: the file may hold wallet credentials in plaintext (NWC connection strings,
            // LND macaroon, Strike API key), so it goes through the one credential writer:
            // owner-only before any content, atomic, under the config lock, and never over a
            // file another process created in the meantime.
            if (!ConfigFile.CreateIfMissing(_configFilePath, json))
            {
                return;
            }

            Console.Error.WriteLine();
            Console.Error.WriteLine("╔══════════════════════════════════════════════════════════════════╗");
            Console.Error.WriteLine("║          Lightning Enable MCP - First Run Setup                  ║");
            Console.Error.WriteLine("╠══════════════════════════════════════════════════════════════════╣");
            Console.Error.WriteLine("║  A default configuration file has been created at:               ║");
            Console.Error.WriteLine($"║  {_configFilePath,-60} ║");
            Console.Error.WriteLine("║                                                                  ║");
            Console.Error.WriteLine("║  Default spending limits (in USD):                               ║");
            Console.Error.WriteLine("║    - Auto-approve:      <= $0.10                                 ║");
            Console.Error.WriteLine("║    - Log & approve:     $0.10 - $1.00                            ║");
            Console.Error.WriteLine("║    - Require confirm:   $1.00 - $10.00                           ║");
            Console.Error.WriteLine("║    - Browser confirm:   $10.00 - $100.00                         ║");
            Console.Error.WriteLine("║    - Max per payment:   $500.00                                  ║");
            Console.Error.WriteLine("║    - Max per session:   $100.00                                  ║");
            Console.Error.WriteLine("║                                                                  ║");
            Console.Error.WriteLine("║  Edit the config file to customize these limits.                 ║");
            Console.Error.WriteLine("║  AI agents CANNOT modify this file.                              ║");
            Console.Error.WriteLine("╚══════════════════════════════════════════════════════════════════╝");
            Console.Error.WriteLine();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Lightning Enable] Could not create default config: {ex.Message}");
        }
    }

    private static UserBudgetConfiguration CreateDefaultConfiguration()
    {
        return new UserBudgetConfiguration
        {
            Currency = "USD",
            Tiers = new TierThresholds
            {
                AutoApprove = 0.10m,
                LogAndApprove = 1.00m,
                FormConfirm = 10.00m,
                UrlConfirm = 100.00m
            },
            Limits = new PaymentLimits
            {
                MaxPerPayment = 500.00m,
                MaxPerSession = 100.00m
            },
            Session = new SessionSettings
            {
                RequireApprovalForFirstPayment = true,
                CooldownSeconds = 2
            }
        };
    }

    private static void ValidateConfiguration(UserBudgetConfiguration config)
    {
        // Make the tier ladder ascend by LOWERING tiers, never raising one. Resetting the
        // whole ladder to the defaults (the old rule) could loosen a tier the operator set,
        // e.g. formConfirm 0.5 -> 10. Same rule as the Python port's clamp_tier_ladder;
        // pinned by shared/partial-tier-fixtures.json.
        var clamped = ClampTierLadder(config.Tiers);
        WarnIfLowered("autoApprove", config.Tiers.AutoApprove, clamped.AutoApprove);
        WarnIfLowered("logAndApprove", config.Tiers.LogAndApprove, clamped.LogAndApprove);
        WarnIfLowered("formConfirm", config.Tiers.FormConfirm, clamped.FormConfirm);
        config.Tiers = clamped;

        // Ensure limits are positive
        if (config.Limits.MaxPerPayment.HasValue && config.Limits.MaxPerPayment.Value <= 0)
        {
            Console.Error.WriteLine("[Lightning Enable] Warning: maxPerPayment must be positive. Using default.");
            config.Limits.MaxPerPayment = new PaymentLimits().MaxPerPayment;
        }

        if (config.Limits.MaxPerSession.HasValue && config.Limits.MaxPerSession.Value <= 0)
        {
            Console.Error.WriteLine("[Lightning Enable] Warning: maxPerSession must be positive. Using default.");
            config.Limits.MaxPerSession = new PaymentLimits().MaxPerSession;
        }

        // Ensure cooldown is reasonable
        if (config.Session.CooldownSeconds < 0 || config.Session.CooldownSeconds > 60)
        {
            Console.Error.WriteLine("[Lightning Enable] Warning: cooldownSeconds should be 0-60. Using default.");
            config.Session.CooldownSeconds = new SessionSettings().CooldownSeconds;
        }
    }

    /// <summary>
    /// Returns an ascending tier ladder: walking from the top down, a tier above the tier
    /// over it is clamped DOWN to that tier's value. No tier is ever raised.
    /// </summary>
    internal static TierThresholds ClampTierLadder(TierThresholds tiers)
    {
        var url = tiers.UrlConfirm;
        var form = Math.Min(tiers.FormConfirm, url);
        var log = Math.Min(tiers.LogAndApprove, form);
        var auto = Math.Min(tiers.AutoApprove, log);
        return new TierThresholds
        {
            AutoApprove = auto,
            LogAndApprove = log,
            FormConfirm = form,
            UrlConfirm = url
        };
    }

    private static void WarnIfLowered(string key, decimal before, decimal after)
    {
        if (after != before)
        {
            Console.Error.WriteLine(
                $"[Lightning Enable] Warning: {key} {before} is above the next tier; lowered to {after} (tiers must ascend).");
        }
    }

    private void LogConfigLoaded(UserBudgetConfiguration config)
    {
        Console.Error.WriteLine($"[Lightning Enable] Loaded budget config from {_configFilePath}");
        Console.Error.WriteLine($"[Lightning Enable] Tiers: auto<=${config.Tiers.AutoApprove:C}, log<=${config.Tiers.LogAndApprove:C}, form<=${config.Tiers.FormConfirm:C}, url<=${config.Tiers.UrlConfirm:C}");

        var maxPayment = config.Limits.MaxPerPayment.HasValue
            ? config.Limits.MaxPerPayment.Value.ToString("C")
            : "unlimited";
        var maxSession = config.Limits.MaxPerSession.HasValue
            ? config.Limits.MaxPerSession.Value.ToString("C")
            : "unlimited";
        Console.Error.WriteLine($"[Lightning Enable] Limits: max/payment={maxPayment}, max/session={maxSession}");
    }

    /// <summary>
    /// Restrict file permissions so only the current user can read/write the
    /// config file. POSIX: 0600 via UnixFileMode (.NET 7+). Windows:
    /// best-effort via icacls (no pywin32-style hard dep). Failures are
    /// logged but non-fatal — the file is already on disk and we don't want
    /// permission-tightening failure to hard-block first-run setup.
    /// </summary>
    /// <summary>
    /// Strict variant for the credential writer: restricts <paramref name="path"/> to the current
    /// user and reports whether that actually happened. POSIX: mode 0600, then verified. Windows:
    /// <c>icacls /inheritance:r /grant:r *&lt;current user SID&gt;:F</c>, which must exit 0.
    /// Never logs; the caller decides what a failure means (for a credential file, not written).
    /// </summary>
    internal static bool TryRestrictFilePermissions(string path, out string? error)
    {
        error = null;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                var mode = File.GetUnixFileMode(path);
                if ((mode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                {
                    error = $"mode is {mode} after restricting";
                    return false;
                }
                return true;
            }

            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrEmpty(sid))
            {
                error = "the current user's SID is unknown";
                return false;
            }
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "icacls",
                ArgumentList = { path, "/inheritance:r", "/grant:r", $"*{sid}:F" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null)
            {
                error = "icacls did not start";
                return false;
            }
            var stderr = p.StandardError.ReadToEndAsync();
            _ = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(10_000))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                error = "icacls timed out";
                return false;
            }
            if (p.ExitCode != 0)
            {
                error = $"icacls exit code {p.ExitCode}: {stderr.GetAwaiter().GetResult().Trim()}";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static void RestrictFilePermissions(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                return;
            }

            // Windows: use icacls. /inheritance:r removes inherited permissions
            // and /grant gives the current user full control.
            var user = Environment.UserName;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "icacls",
                ArgumentList = { path, "/inheritance:r", "/grant", $"{user}:F" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null)
            {
                // Copilot review on PR #21: previously silent. Surface a
                // warning so operators know the config file's perms were
                // not actually restricted on this run.
                Console.Error.WriteLine(
                    $"[Lightning Enable] Warning: icacls did not start (Process.Start returned null) — "
                    + $"perms NOT restricted on {path}. Run `icacls {path} /inheritance:r /grant {Environment.UserName}:F` manually.");
                return;
            }
            if (!p.WaitForExit(5_000))
            {
                p.Kill(entireProcessTree: true);
                Console.Error.WriteLine($"[Lightning Enable] Warning: icacls timeout restricting {path}");
                return;
            }
            if (p.ExitCode != 0)
            {
                var err = p.StandardError.ReadToEnd().Trim();
                Console.Error.WriteLine($"[Lightning Enable] Warning: icacls rc={p.ExitCode} on {path}: {err}");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Lightning Enable] Warning: could not restrict permissions on {path}: {ex.Message}");
        }
    }
}
