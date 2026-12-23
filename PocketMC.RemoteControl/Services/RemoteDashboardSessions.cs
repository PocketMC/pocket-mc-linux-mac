using System.Security.Cryptography;
using PocketMC.Core.Models;

namespace PocketMC.RemoteControl.Services;

// A session is local to one host lifetime and one signed-in device. Never use
// the persisted security stamp itself as the bearer cookie.
internal sealed class RemoteDashboardSessions
{
    internal sealed record Access(bool Owner, RemoteControlUser? Operator)
    {
        public bool CanAccess(Guid id) => Owner || Operator?.CanAccessInstance(id) == true;
        public bool Allows(Func<RemoteControlUser, bool> permission) => Owner || (Operator != null && permission(Operator));
    }

    private sealed record Session(string? UserId, string Username, string PasswordHash, string? Stamp, DateTimeOffset Expires);
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private const int SessionLimit = 512;

    public string Create(RemoteControlSettings settings, RemoteControlUser? user)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in _sessions.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToArray())
                _sessions.Remove(expired);
            if (_sessions.Count >= SessionLimit)
                _sessions.Remove(_sessions.MinBy(e => e.Value.Expires).Key);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _sessions.Add(token, new(user?.Id, user?.Username ?? settings.Username ?? "",
                user?.PasswordHash ?? settings.PasswordHash ?? "", settings.SecurityStamp, now.AddDays(1)));
            return token;
        }
    }

    public Access? Resolve(string? token, RemoteControlSettings settings)
    {
        if (token == null || token.Length != 64) return null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(token, out var session)) return null;
            var user = session.UserId == null ? null : settings.Users?.FirstOrDefault(u => u.Id == session.UserId);
            var hash = session.UserId == null ? settings.PasswordHash : user?.PasswordHash;
            var name = session.UserId == null ? settings.Username ?? "" : user?.Username;
            if (session.Expires <= DateTimeOffset.UtcNow || settings.SecurityStamp != session.Stamp ||
                string.IsNullOrWhiteSpace(hash) || hash != session.PasswordHash || name != session.Username)
            {
                _sessions.Remove(token);
                return null;
            }
            return new(session.UserId == null, user);
        }
    }

    public void Revoke(string? token) { lock (_gate) { if (token != null) _sessions.Remove(token); } }
    public void Clear() { lock (_gate) _sessions.Clear(); }
}
