namespace Motee.Application.Common;

// Whether a list includes what has been put away.
//
// One tri-state rather than the pair of booleans the documents library uses. Two flags
// cannot express "show me the archive and nothing else", which is the one view an
// archive screen is for — documents needed a second endpoint to get it, and a second
// endpoint is a second set of filters, a second permission and a second answer to the
// same question.
//
// Defaults to Exclude everywhere, which is the point of archiving: a review signed off
// three years ago should not be in the way of this cycle's, and an archive nobody has
// to opt out of is just a longer list.
public enum ArchiveFilter
{
    // The live list. What every screen gets unless it says otherwise.
    Exclude,

    // Both, for a search across everything.
    Include,

    // The archive on its own, which is what a "Restore" screen shows.
    Only,
}
