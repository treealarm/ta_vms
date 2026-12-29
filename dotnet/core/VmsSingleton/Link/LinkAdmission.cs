using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace VmsSingleton.Link;

/// <summary>Validity window of a validated certificate chain (notBefore max, notAfter min).</summary>
public readonly record struct LinkCertificateBounds(DateTimeOffset NotBeforeUtc, DateTimeOffset NotAfterUtc)
{
  public static LinkCertificateBounds FromCertificate(X509Certificate2 certificate) => new(
    new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero),
    new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero));

  public static LinkCertificateBounds Combine(LinkCertificateBounds left, LinkCertificateBounds right) => new(
    left.NotBeforeUtc > right.NotBeforeUtc ? left.NotBeforeUtc : right.NotBeforeUtc,
    left.NotAfterUtc < right.NotAfterUtc ? left.NotAfterUtc : right.NotAfterUtc);
}

public enum LinkAdmissionState
{
  Valid,
  Expired,
  NotYetValid,
  ClockRollback,
}

/// <summary>
/// The time-bounded admission of one open link session. It is fixed at handshake time from the
/// certificates of both sides and the trusted chain: the earliest notAfter is the UTC boundary and
/// the remaining duration measured on the monotonic clock is an independent boundary, so moving
/// the wall clock back cannot extend the admission.
/// </summary>
public sealed class LinkAdmission
{
  private readonly object _gate = new();
  private readonly TimeProvider _time;
  private readonly long _startTimestamp;
  private readonly TimeSpan _monotonicDuration;
  private DateTimeOffset _maxObservedUtc;

  public DateTimeOffset OpenedUtc { get; }
  public DateTimeOffset NotBeforeUtc { get; }
  public DateTimeOffset NotAfterUtc { get; }
  public DateTimeOffset ExpiresUtc => NotAfterUtc;

  private LinkAdmission(
    TimeProvider time, DateTimeOffset openedUtc, DateTimeOffset notBeforeUtc, DateTimeOffset notAfterUtc)
  {
    _time = time;
    OpenedUtc = openedUtc;
    NotBeforeUtc = notBeforeUtc;
    NotAfterUtc = notAfterUtc;
    _maxObservedUtc = openedUtc;
    _startTimestamp = time.GetTimestamp();
    _monotonicDuration = notAfterUtc - openedUtc;
  }

  public static LinkAdmission Create(
    TimeProvider time, LinkCertificateBounds own, LinkCertificateBounds peer)
  {
    var combined = LinkCertificateBounds.Combine(own, peer);
    return new LinkAdmission(time, time.GetUtcNow(), combined.NotBeforeUtc, combined.NotAfterUtc);
  }

  public LinkAdmissionState Check()
  {
    lock (_gate)
    {
      var now = _time.GetUtcNow();
      if (now > NotAfterUtc)
        return LinkAdmissionState.Expired;
      if (now < NotBeforeUtc)
        return LinkAdmissionState.NotYetValid;
      if (_monotonicDuration <= TimeSpan.Zero || _time.GetElapsedTime(_startTimestamp) >= _monotonicDuration)
        return LinkAdmissionState.Expired;
      if (now + LinkRoutes.ClockBackwardTolerance < _maxObservedUtc)
        return LinkAdmissionState.ClockRollback;
      if (now > _maxObservedUtc)
        _maxObservedUtc = now;
      return LinkAdmissionState.Valid;
    }
  }

  /// <summary>Time until the UTC or monotonic boundary, whichever comes first.</summary>
  public TimeSpan Remaining()
  {
    lock (_gate)
    {
      var utc = NotAfterUtc - _time.GetUtcNow();
      var monotonic = _monotonicDuration - _time.GetElapsedTime(_startTimestamp);
      return utc < monotonic ? utc : monotonic;
    }
  }
}

/// <summary>
/// Canonical fingerprint of the trust binding of one contour to its parent. Deployment policy
/// (services, scope) is read from the current membership snapshot per call and is deliberately not
/// part of the binding; identity, membership epoch, pinned certificate and pinned address are.
/// </summary>
public static class LinkBindings
{
  public static string ForSiteMember(
    LinkOptions options, LinkMembershipDocument document, LinkMember member)
  {
    var builder = new StringBuilder();
    Append(builder, "site", options.Identity);
    Append(builder, "authority", document.AuthorityId);
    Append(builder, "site-identity", document.Site.Identity);
    Append(builder, "site-cert", document.Site.CertSha256);
    Append(builder, "member", member.ServerId);
    Append(builder, "membership", member.MembershipId);
    Append(builder, "link", member.LinkId);
    Append(builder, "identity", member.Identity);
    Append(builder, "cert", member.CertSha256);
    Append(builder, "reverse", member.ReverseAddress);
    return Hash(builder);
  }

  public static string ForNodeMember(
    LinkOptions options, LinkMembershipDocument document, LinkMember self)
  {
    var builder = new StringBuilder();
    Append(builder, "node", options.Identity);
    Append(builder, "authority", document.AuthorityId);
    Append(builder, "site-identity", document.Site.Identity);
    Append(builder, "site-cert", document.Site.CertSha256);
    Append(builder, "site-link", document.Site.LinkAddress);
    Append(builder, "member", self.ServerId);
    Append(builder, "membership", self.MembershipId);
    Append(builder, "link", self.LinkId);
    Append(builder, "identity", self.Identity);
    Append(builder, "cert", self.CertSha256);
    Append(builder, "reverse", self.ReverseAddress);
    return Hash(builder);
  }

  private static void Append(StringBuilder builder, string name, string? value)
  {
    builder.Append(name).Append('=').Append(value?.Trim() ?? string.Empty).Append('\n');
  }

  private static string Hash(StringBuilder builder) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
}
