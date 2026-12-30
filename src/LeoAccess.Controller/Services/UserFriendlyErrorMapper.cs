using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using LeoAccess.Security;

namespace LeoAccess.Controller.Services;

public static partial class UserFriendlyErrorMapper
{
    [GeneratedRegex(@"\bHTTP\s+\d{3}\b|\(\d{3}\)|\bstatus\s*code\s*:?\s*\d{3}\b", RegexOptions.IgnoreCase)]
    private static partial Regex HttpCodePattern();

    [GeneratedRegex(@"\b([A-Za-z0-9_]+\.)*[A-Za-z0-9_]*Exception\b:?", RegexOptions.IgnoreCase)]
    private static partial Regex ExceptionNamePattern();

    public static string ToFriendlyMessage(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is AuthApiException authEx)
        {
            return authEx.ErrorCode switch
            {
                "invalid_email" => "Please enter a valid email address.",
                "invalid_credentials" => "We couldn't sign you in with those details. Check your email address and password, or use Forgot password.",
                "incorrect_password" => "Incorrect password. Please try again.",
                "email_not_verified" => "Please verify your email address before signing in. Check your inbox for the verification link or click Resend Verification Email.",
                "activation_required" => "Your email is verified. Enter Administrator-issued activation key to activate your account.",
                "activation_key_invalid" => "That activation key is invalid. Check the key and try again.",
                "activation_key_expired" => "That activation key has expired. Ask an Administrator for a new key.",
                "activation_key_revoked" => "That activation key has been revoked. Ask an Administrator for a new key.",
                "activation_key_exhausted" => "That activation key has already been used. Ask an Administrator for a new key.",
                "activation_key_email_mismatch" => "That activation key is assigned to a different email address.",
                "activation_key_role_invalid" => "That activation key cannot provision this account type.",
                "insufficient_leon" => "Your Leon balance is empty. Top up your Leon balance before connecting.",
                "weak_password" => "Choose at least 8 characters with uppercase, lowercase, a number and a special symbol.",
                "account_already_active" => "This account is already active. You can sign in now.",
                "account_locked" => "This account is temporarily locked due to too many failed sign-in attempts. Wait a few minutes or reset your password.",
                "account_disabled" => "This account has been suspended. Contact Administrator for assistance.",
                "wrong_portal_role" => CleanTechnicalNoise(AuditSecretRedactor.Sanitize(authEx.Message)),
                "session_expired" => "Your session has expired. Please sign in again.",
                "rate_limited" => "Too many requests were sent too quickly. Wait a moment and try again.",
                _ => ToFriendlyMessage(authEx.Message)
            };
        }

        if (exception is HttpRequestException httpEx && httpEx.InnerException is SocketException)
        {
            return "Unable to reach your Leo Access server. Check your internet connection or verify the server address in Settings.";
        }

        if (exception is TaskCanceledException or TimeoutException)
        {
            return "The request timed out while waiting for a response. Please check your network and try again.";
        }

        return ToFriendlyMessage(exception.Message);
    }

    public static string ToFriendlyMessage(string? technicalMessage)
    {
        var sanitized = AuditSecretRedactor.Sanitize(technicalMessage ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return "Unable to complete that action right now. Try refreshing or check your connection.";
        }

        if (sanitized.Contains("PendingApproval", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("waiting for approval", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("must be approved", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("not approved", StringComparison.OrdinalIgnoreCase))
        {
            return "This computer is awaiting approval. Open Awaiting Approval and approve the Host before connecting.";
        }

        if (sanitized.Contains("AuthorisationRejected", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("rejected by host", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("rejected the session", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("declined the connection", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("declined by", StringComparison.OrdinalIgnoreCase)
            || (sanitized.Contains("session", StringComparison.OrdinalIgnoreCase)
                && sanitized.Contains("reject", StringComparison.OrdinalIgnoreCase)))
        {
            return "The host could not be reached.";
        }

        if (sanitized.Contains("not online", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("currently offline", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("host is offline", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("device is offline", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("no active connection for host", StringComparison.OrdinalIgnoreCase))
        {
            return "Host is offline at the moment.";
        }

        if (sanitized.Contains("HubException", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("SignalR", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("WebSocket", StringComparison.OrdinalIgnoreCase))
        {
            if (sanitized.Contains("offline", StringComparison.OrdinalIgnoreCase)
                || sanitized.Contains("unreachable", StringComparison.OrdinalIgnoreCase))
            {
                return "Host is offline at the moment.";
            }

            if (sanitized.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
                || sanitized.Contains("forbidden", StringComparison.OrdinalIgnoreCase)
                || sanitized.Contains("denied", StringComparison.OrdinalIgnoreCase))
            {
                return "You don't currently have permission for that action on this computer.";
            }

            return "Reconnecting to the Leo Access service...";
        }

        if (sanitized.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("No such host", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("Name or service not known", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("Unable to connect", StringComparison.OrdinalIgnoreCase))
        {
            return "Unable to reach your Leo Access server. Make sure the server is online and the address in Settings is correct.";
        }

        if (sanitized.Contains("email_not_verified", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("verify your email", StringComparison.OrdinalIgnoreCase))
        {
            return "Please verify your email address before signing in. Check your inbox for the verification link or click Resend Verification Email.";
        }

        if (sanitized.Contains("activation_required", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("activation key", StringComparison.OrdinalIgnoreCase))
        {
            return "Your email is verified. Enter Administrator-issued activation key to activate your account.";
        }

        if (sanitized.Contains("session_expired", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("session has expired", StringComparison.OrdinalIgnoreCase))
        {
            return "Your session has expired. Please sign in again.";
        }

        if (sanitized.Contains("account_disabled", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("account has been disabled", StringComparison.OrdinalIgnoreCase))
        {
            return "This account has been disabled. Contact Administrator for assistance.";
        }

        if (sanitized.Contains("401", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("Invalid credentials", StringComparison.OrdinalIgnoreCase))
        {
            return "We couldn't sign you in with those details. Check your email address and password, or use Forgot password.";
        }

        if (sanitized.Contains("403", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
        {
            return "Your account doesn't have access to complete that step, or this computer still needs approval.";
        }

        if (sanitized.Contains("404", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("NotFound", StringComparison.OrdinalIgnoreCase))
        {
            return "The requested item is no longer available.";
        }

        if (sanitized.Contains("429", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase))
        {
            return "Too many attempts were sent too quickly. Wait a moment and try again.";
        }

        if (sanitized.Contains("500", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("502", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("503", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("504", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("Response status code does not indicate success", StringComparison.OrdinalIgnoreCase))
        {
            return "The server is temporarily unavailable. Please try again in a moment.";
        }

        if (sanitized.Contains("DEVICE_PENDING_APPROVAL", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("pending approval", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("not approved", StringComparison.OrdinalIgnoreCase))
        {
            return "This Host is waiting for administrator approval.";
        }

        if (sanitized.Contains("RE_ENROLLED_KEY_ROTATED", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("re-enrolled with new", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("key rotation", StringComparison.OrdinalIgnoreCase))
        {
            return "The Host was updated with a new invitation; reconnecting.";
        }

        if (sanitized.Contains("DEVICE_REVOKED", StringComparison.OrdinalIgnoreCase)
            || (sanitized.Contains("revoked", StringComparison.OrdinalIgnoreCase)
                && (sanitized.Contains("computer", StringComparison.OrdinalIgnoreCase)
                    || sanitized.Contains("device", StringComparison.OrdinalIgnoreCase)
                    || sanitized.Contains("host", StringComparison.OrdinalIgnoreCase))))
        {
            return "Access to this computer was revoked.";
        }

        if (sanitized.Contains("SESSION_REVOKED", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("Terminated by LEO ACCESS User", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("session was ended", StringComparison.OrdinalIgnoreCase))
        {
            return "The remote session was ended.";
        }

        if (sanitized.Contains("revoked", StringComparison.OrdinalIgnoreCase)
            && sanitized.Contains("session", StringComparison.OrdinalIgnoreCase))
        {
            return "The remote session was ended.";
        }

        if (sanitized.Contains("Backend Server URL", StringComparison.OrdinalIgnoreCase)
            || sanitized.Contains("Backend URL", StringComparison.OrdinalIgnoreCase))
        {
            return "No server address is configured yet. Open Settings → Server & Network Configuration.";
        }

        if (string.Equals(sanitized, "Connection failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sanitized, "Connection failed.", StringComparison.OrdinalIgnoreCase))
        {
            return "Host is offline at the moment.";
        }

        return CleanTechnicalNoise(sanitized);
    }

    public static string CleanTechnicalNoise(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return string.Empty;

        var firstLine = message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        var cleaned = HttpCodePattern().Replace(firstLine, string.Empty);
        cleaned = ExceptionNamePattern().Replace(cleaned, string.Empty);
        cleaned = Regex.Replace(cleaned, @"\b(GET|POST|PUT|DELETE|PATCH)\s+/\S+\s*(failed)?\s*:?", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim(' ', ':', '-', '—');

        if (string.IsNullOrWhiteSpace(cleaned)
            || string.Equals(cleaned, "Connection failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cleaned, "Connection failed.", StringComparison.OrdinalIgnoreCase))
        {
            return "Host is offline at the moment.";
        }

        return cleaned;
    }
}
