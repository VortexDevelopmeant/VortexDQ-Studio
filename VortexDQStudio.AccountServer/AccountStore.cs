using Microsoft.Data.Sqlite;

namespace VortexDQStudio.AccountServer;

public sealed record UserRecord(string Id, string Email, string DisplayName, string? PasswordHash, bool EmailVerified, string? GoogleSubject);

/// <summary>SQLite storage. Codes and refresh tokens are stored only as SHA-256 digests.</summary>
public sealed class AccountStore
{
    private readonly string _connectionString;
    private readonly object _sync = new();

    public AccountStore(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        using var connection = Open();
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS users (
                id TEXT PRIMARY KEY, email TEXT NOT NULL UNIQUE COLLATE NOCASE, display_name TEXT NOT NULL,
                password_hash TEXT NULL, email_verified INTEGER NOT NULL DEFAULT 0, google_subject TEXT NULL UNIQUE,
                created_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS codes (
                user_id TEXT NOT NULL, purpose TEXT NOT NULL, code_digest TEXT NOT NULL, expires_at INTEGER NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (user_id, purpose));
            CREATE TABLE IF NOT EXISTS refresh_tokens (
                digest TEXT PRIMARY KEY, user_id TEXT NOT NULL, expires_at INTEGER NOT NULL, revoked INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS oauth_states (
                state_digest TEXT PRIMARY KEY, code_challenge TEXT NOT NULL, app_redirect TEXT NOT NULL, expires_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS exchange_codes (
                digest TEXT PRIMARY KEY, user_id TEXT NOT NULL, code_challenge TEXT NOT NULL, expires_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS relay_clients (
                client_id TEXT PRIMARY KEY, user_id TEXT NOT NULL, created_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS site_links (
                site_id TEXT PRIMARY KEY, user_id TEXT NOT NULL UNIQUE, linked_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS relay_passes (
                code_digest TEXT PRIMARY KEY, user_id TEXT NOT NULL, room TEXT NOT NULL, host_client_id TEXT NOT NULL,
                expires_at INTEGER NOT NULL, guest_client_id TEXT NULL, redeemed_at INTEGER NULL);
            """);
    }

    /// <summary>
    /// Binds a studio's relay client ID to the first account that asks for a token for it, so
    /// nobody else can obtain a token that speaks as that studio. True when it belongs to this user.
    /// </summary>
    public bool ClaimRelayClient(string clientId, string userId, DateTimeOffset now)
    {
        lock (_sync)
        {
            using var connection = Open();
            Execute(connection, "INSERT OR IGNORE INTO relay_clients (client_id, user_id, created_at) VALUES ($c, $u, $n)",
                ("$c", clientId), ("$u", userId), ("$n", now.ToUnixTimeSeconds()));
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT user_id FROM relay_clients WHERE client_id = $c";
            read.Parameters.AddWithValue("$c", clientId);
            return read.ExecuteScalar() is string owner && owner == userId;
        }
    }

    public bool IsRelayClientClaimed(string clientId)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT 1 FROM relay_clients WHERE client_id = $c";
            read.Parameters.AddWithValue("$c", clientId);
            return read.ExecuteScalar() is not null;
        }
    }

    /// <summary>Stores an invite's guest pass (only the digest of the invite code is kept).</summary>
    public void SaveRelayPass(string codeDigest, string userId, string room, string hostClientId, DateTimeOffset expires, DateTimeOffset now)
    {
        lock (_sync)
        {
            using var connection = Open();
            Execute(connection, "DELETE FROM relay_passes WHERE expires_at < $n AND (redeemed_at IS NULL OR redeemed_at < $old)",
                ("$n", now.ToUnixTimeSeconds()), ("$old", (now - RelayPass.GuestSession).ToUnixTimeSeconds()));
            Execute(connection, """
                INSERT INTO relay_passes (code_digest, user_id, room, host_client_id, expires_at) VALUES ($d, $u, $r, $h, $e)
                ON CONFLICT (code_digest) DO NOTHING
                """,
                ("$d", codeDigest), ("$u", userId), ("$r", room), ("$h", hostClientId), ("$e", expires.ToUnixTimeSeconds()));
        }
    }

    /// <summary>
    /// Redeems a guest pass for one guest client ID. The first guest to redeem it owns it; that
    /// guest may redeem it again (to refresh its relay token) for <see cref="RelayPass.GuestSession"/>.
    /// </summary>
    public RelayPass? RedeemRelayPass(string code, string guestClientId, DateTimeOffset now)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT room, host_client_id, expires_at, guest_client_id, redeemed_at FROM relay_passes WHERE code_digest = $d";
            read.Parameters.AddWithValue("$d", Secrets.Digest(code));
            using var reader = read.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            var room = reader.GetString(0);
            var host = reader.GetString(1);
            var expires = reader.GetInt64(2);
            var guest = reader.IsDBNull(3) ? null : reader.GetString(3);
            var redeemed = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4);
            reader.Close();
            if (guest is null)
            {
                if (expires < now.ToUnixTimeSeconds())
                {
                    return null;
                }

                Execute(connection, "UPDATE relay_passes SET guest_client_id = $g, redeemed_at = $n WHERE code_digest = $d AND guest_client_id IS NULL",
                    ("$g", guestClientId), ("$n", now.ToUnixTimeSeconds()), ("$d", Secrets.Digest(code)));
                return new RelayPass(room, host, now + RelayPass.GuestSession);
            }

            var sessionEnds = DateTimeOffset.FromUnixTimeSeconds(redeemed!.Value) + RelayPass.GuestSession;
            return guest == guestClientId && sessionEnds > now ? new RelayPass(room, host, sessionEnds) : null;
        }
    }

    public bool RevokeRelayPass(string codeDigest, string userId)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM relay_passes WHERE code_digest = $d AND user_id = $u";
            command.Parameters.AddWithValue("$d", codeDigest);
            command.Parameters.AddWithValue("$u", userId);
            return command.ExecuteNonQuery() > 0;
        }
    }

    public UserRecord? FindByEmail(string email) => QueryUser("SELECT id, email, display_name, password_hash, email_verified, google_subject FROM users WHERE email = $v", email);

    public UserRecord? FindById(string id) => QueryUser("SELECT id, email, display_name, password_hash, email_verified, google_subject FROM users WHERE id = $v", id);

    public UserRecord? FindByGoogleSubject(string subject) => QueryUser("SELECT id, email, display_name, password_hash, email_verified, google_subject FROM users WHERE google_subject = $v", subject);

    public UserRecord Create(string email, string displayName, string? passwordHash, bool verified, string? googleSubject, DateTimeOffset now)
    {
        var user = new UserRecord(Guid.NewGuid().ToString("N"), email, displayName, passwordHash, verified, googleSubject);
        Run("INSERT INTO users (id, email, display_name, password_hash, email_verified, google_subject, created_at) VALUES ($id, $email, $name, $hash, $verified, $google, $now)",
            ("$id", user.Id), ("$email", email), ("$name", displayName), ("$hash", (object?)passwordHash ?? DBNull.Value),
            ("$verified", verified ? 1 : 0), ("$google", (object?)googleSubject ?? DBNull.Value), ("$now", now.ToUnixTimeSeconds()));
        return user;
    }

    /// <summary>
    /// The local record for a vortexdq.com website account (one account for the site and the
    /// app). Created on first use and kept in step with the website's email and display name.
    /// </summary>
    public UserRecord LinkSiteAccount(string siteId, string email, string displayName, DateTimeOffset now)
    {
        email = string.IsNullOrWhiteSpace(email) ? $"site-{siteId}@accounts.vortexdq.invalid" : email.Trim();
        displayName = string.IsNullOrWhiteSpace(displayName) ? email.Split('@')[0] : displayName.Trim();
        if (displayName.Length > 64) displayName = displayName[..64];
        lock (_sync)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT user_id FROM site_links WHERE site_id = $s";
            read.Parameters.AddWithValue("$s", siteId);
            if (read.ExecuteScalar() is string linkedId && FindById(linkedId) is { } linked)
            {
                if (linked.DisplayName != displayName)
                {
                    Execute(connection, "UPDATE users SET display_name = $n WHERE id = $id", ("$n", displayName), ("$id", linked.Id));
                }

                if (!string.Equals(linked.Email, email, StringComparison.OrdinalIgnoreCase) && FindByEmail(email) is null)
                {
                    Execute(connection, "UPDATE users SET email = $e WHERE id = $id", ("$e", email), ("$id", linked.Id));
                }

                return FindById(linked.Id)!;
            }

            // Never adopt an existing record just because the address matches: neither side has
            // proven the other owns it, so that would let one account take over another. A taken
            // address gets a placeholder; the website account is identified by its id alone.
            if (FindByEmail(email) is not null)
            {
                email = $"site-{siteId}@accounts.vortexdq.invalid";
            }

            var user = Create(email, displayName, null, true, null, now);
            Execute(connection, "INSERT OR REPLACE INTO site_links (site_id, user_id, linked_at) VALUES ($s, $u, $n)",
                ("$s", siteId), ("$u", user.Id), ("$n", now.ToUnixTimeSeconds()));
            return user;
        }
    }

    public void MarkVerified(string userId) => Run("UPDATE users SET email_verified = 1 WHERE id = $id", ("$id", userId));

    public void SetPassword(string userId, string hash) => Run("UPDATE users SET password_hash = $hash WHERE id = $id", ("$id", userId), ("$hash", hash));

    /// <summary>
    /// Links a Google identity. A password set on a never-verified account was not proven by the
    /// email owner (it may come from someone who pre-registered the address), so it is removed.
    /// </summary>
    public void LinkGoogle(string userId, string subject) =>
        Run("UPDATE users SET google_subject = $s, password_hash = CASE WHEN email_verified = 1 THEN password_hash ELSE NULL END, email_verified = 1 WHERE id = $id",
            ("$id", userId), ("$s", subject));

    public void SaveCode(string userId, string purpose, string code, DateTimeOffset expires) =>
        Run("INSERT OR REPLACE INTO codes (user_id, purpose, code_digest, expires_at, attempts) VALUES ($u, $p, $d, $e, 0)",
            ("$u", userId), ("$p", purpose), ("$d", Secrets.Digest(code)), ("$e", expires.ToUnixTimeSeconds()));

    /// <summary>Checks a code (5 attempts, then it is burned) and consumes it on success.</summary>
    public bool ConsumeCode(string userId, string purpose, string code, DateTimeOffset now)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT code_digest, expires_at, attempts FROM codes WHERE user_id = $u AND purpose = $p";
            read.Parameters.AddWithValue("$u", userId);
            read.Parameters.AddWithValue("$p", purpose);
            using var reader = read.ExecuteReader();
            if (!reader.Read())
            {
                return false;
            }

            var digest = reader.GetString(0);
            var expires = reader.GetInt64(1);
            var attempts = reader.GetInt64(2);
            reader.Close();
            if (expires < now.ToUnixTimeSeconds() || attempts >= 5)
            {
                Execute(connection, "DELETE FROM codes WHERE user_id = $u AND purpose = $p", ("$u", userId), ("$p", purpose));
                return false;
            }

            if (!string.Equals(digest, Secrets.Digest(code), StringComparison.Ordinal))
            {
                Execute(connection, "UPDATE codes SET attempts = attempts + 1 WHERE user_id = $u AND purpose = $p", ("$u", userId), ("$p", purpose));
                return false;
            }

            Execute(connection, "DELETE FROM codes WHERE user_id = $u AND purpose = $p", ("$u", userId), ("$p", purpose));
            return true;
        }
    }

    public void SaveRefreshToken(string token, string userId, DateTimeOffset expires) =>
        Run("INSERT INTO refresh_tokens (digest, user_id, expires_at, revoked) VALUES ($d, $u, $e, 0)",
            ("$d", Secrets.Digest(token)), ("$u", userId), ("$e", expires.ToUnixTimeSeconds()));

    /// <summary>Consumes a refresh token (rotation): returns its user, or null if invalid, expired or reused.</summary>
    public string? ConsumeRefreshToken(string token, DateTimeOffset now)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT user_id, expires_at, revoked FROM refresh_tokens WHERE digest = $d";
            read.Parameters.AddWithValue("$d", Secrets.Digest(token));
            using var reader = read.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            var userId = reader.GetString(0);
            var expires = reader.GetInt64(1);
            var revoked = reader.GetInt64(2) != 0;
            reader.Close();
            if (revoked)
            {
                // A rotated token presented again means it leaked: end every session of that user.
                Execute(connection, "UPDATE refresh_tokens SET revoked = 1 WHERE user_id = $u", ("$u", userId));
                return null;
            }

            Execute(connection, "UPDATE refresh_tokens SET revoked = 1 WHERE digest = $d", ("$d", Secrets.Digest(token)));
            return expires >= now.ToUnixTimeSeconds() ? userId : null;
        }
    }

    public void RevokeRefreshToken(string token) => Run("UPDATE refresh_tokens SET revoked = 1 WHERE digest = $d", ("$d", Secrets.Digest(token)));

    public void RevokeAllSessions(string userId) => Run("UPDATE refresh_tokens SET revoked = 1 WHERE user_id = $u", ("$u", userId));

    public void SaveOAuthState(string state, string codeChallenge, string appRedirect, DateTimeOffset expires) =>
        Run("INSERT INTO oauth_states (state_digest, code_challenge, app_redirect, expires_at) VALUES ($s, $c, $r, $e)",
            ("$s", Secrets.Digest(state)), ("$c", codeChallenge), ("$r", appRedirect), ("$e", expires.ToUnixTimeSeconds()));

    public (string CodeChallenge, string AppRedirect)? ConsumeOAuthState(string state, DateTimeOffset now)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT code_challenge, app_redirect, expires_at FROM oauth_states WHERE state_digest = $s";
            read.Parameters.AddWithValue("$s", Secrets.Digest(state));
            using var reader = read.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            var result = (reader.GetString(0), reader.GetString(1));
            var expires = reader.GetInt64(2);
            reader.Close();
            Execute(connection, "DELETE FROM oauth_states WHERE state_digest = $s", ("$s", Secrets.Digest(state)));
            return expires >= now.ToUnixTimeSeconds() ? result : null;
        }
    }

    public void SaveExchangeCode(string code, string userId, string codeChallenge, DateTimeOffset expires) =>
        Run("INSERT INTO exchange_codes (digest, user_id, code_challenge, expires_at) VALUES ($d, $u, $c, $e)",
            ("$d", Secrets.Digest(code)), ("$u", userId), ("$c", codeChallenge), ("$e", expires.ToUnixTimeSeconds()));

    public string? ConsumeExchangeCode(string code, string verifier, DateTimeOffset now)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT user_id, code_challenge, expires_at FROM exchange_codes WHERE digest = $d";
            read.Parameters.AddWithValue("$d", Secrets.Digest(code));
            using var reader = read.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            var userId = reader.GetString(0);
            var challenge = reader.GetString(1);
            var expires = reader.GetInt64(2);
            reader.Close();
            Execute(connection, "DELETE FROM exchange_codes WHERE digest = $d", ("$d", Secrets.Digest(code)));
            return expires >= now.ToUnixTimeSeconds() && Secrets.PkceMatches(verifier, challenge) ? userId : null;
        }
    }

    private UserRecord? QueryUser(string sql, string value)
    {
        lock (_sync)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$v", value);
            using var reader = command.ExecuteReader();
            return reader.Read()
                ? new UserRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4) != 0, reader.IsDBNull(5) ? null : reader.GetString(5))
                : null;
        }
    }

    private void Run(string sql, params (string Name, object Value)[] parameters)
    {
        lock (_sync)
        {
            using var connection = Open();
            Execute(connection, sql, parameters);
        }
    }

    private static void Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
