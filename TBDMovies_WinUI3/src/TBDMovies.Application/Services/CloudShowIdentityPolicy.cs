using System;
using TBDMovies.Domain.Library.Shows;

namespace TBDMovies.Application.Services;

/// <summary>
/// Decides what opening a cloud (provider-identified) show may do with an existing catalog row
/// that merely shares its normalized sort title.
/// <para>
/// A sort title is not identity: a same-title local show can be a different year or a remake.
/// Returning that row as if it were the requested provider show would send the cloud show's
/// watch/rate/relink actions to the wrong series, so an unmatched row is adopted only with
/// positive evidence - both years known and equal - and the caller must attach the provider
/// identity in the same unit of work before returning the row. Anything else is rejected:
/// the sort-title unique index also forbids creating a second row beside it, so the caller
/// surfaces "cannot open" instead of guessing.
/// </para>
/// </summary>
public static class CloudShowIdentityPolicy
{
    public enum SortTitleMatch
    {
        /// <summary>No row owns the sort title; the caller creates the cloud row.</summary>
        None,

        /// <summary>
        /// The row already carries the requested provider identity. Normally unreachable (the
        /// external-id lookup finds it first); returning it needs no write.
        /// </summary>
        AlreadyIdentified,

        /// <summary>
        /// The row is unmatched but the years agree, so it may be adopted: the caller attaches
        /// the provider/external id (preserving the row's local fields) in the same unit of
        /// work, then returns it. It stays a local row - never flagged cloud-only.
        /// </summary>
        AdoptUnmatched,

        /// <summary>
        /// The row must not be returned for this cloud show and no duplicate may be created
        /// beside it. The caller returns null.
        /// </summary>
        Reject,
    }

    public static SortTitleMatch Classify(TvShow? sortTitleOwner, string externalId, int? cloudYear)
    {
        if (sortTitleOwner is null)
        {
            return SortTitleMatch.None;
        }

        var ownerExternalId = sortTitleOwner.Data.ExternalId;
        if (!string.IsNullOrWhiteSpace(ownerExternalId))
        {
            var sameIdentity =
                string.Equals(sortTitleOwner.Data.Provider, "TMDB", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ownerExternalId.Trim(), externalId?.Trim(), StringComparison.Ordinal);
            return sameIdentity ? SortTitleMatch.AlreadyIdentified : SortTitleMatch.Reject;
        }

        // Unmatched row: title alone is not evidence. Require both years known and equal;
        // an unknown year on either side (the common filename-import case) does not adopt.
        var ownerYear = sortTitleOwner.Data.Year;
        // Audit 2026-12-29 B: year 0 is "unknown" stored as a number, not evidence -
        // 0 == 0 must not adopt a possibly different same-title show.
        return ownerYear is > 0 && cloudYear is > 0 && ownerYear.Value == cloudYear.Value
            ? SortTitleMatch.AdoptUnmatched
            : SortTitleMatch.Reject;
    }
}
