using Bobcat.EventModel;
using Bobcat.EventModel.Emlang;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// Two chapters of the K9CRUSH board the CritterCrush sample (JasperFx/CritterStackSamples) grows from, trimmed to
/// the steps and tests GH-6075 and GH-6077 were found with, and imported with the flags the sample's friction log
/// records for them.
/// </summary>
internal static class K9CrushBoards
{
    /// <summary>
    /// FosteringADog, trimmed: <c>PlaceDogInFoster</c>'s identity is the board's own <c>fosterApplicationId</c>, so
    /// the stub gets no <c>Id</c> (GH-6075).
    /// </summary>
    internal const string FosteringADog =
        """
        slices:
          FosteringADog:
            steps:
            - t: Foster Caregiver/Foster Program
            - c: Foster Caregiver/Apply To Foster
              props:
                hasGarden: 'true'
            - e: Foster Caregiver/Foster Application Submitted
            - t: Admin/Approve Foster Caregiver
            - c: Admin/Approve Foster Caregiver
            - e: Admin/Foster Caregiver Approved
            - t: Admin/Place Dog In Foster
            - c: Admin/Place Dog In Foster
              props:
                dogListingId: dog_71
                fosterApplicationId: foster_318
            - e: Admin/Dog Placed In Foster
            tests:
              FosterApplicationSubmitted:
                when:
                - c: Foster Caregiver/Apply To Foster
                then:
                - e: Foster Caregiver/Foster Application Submitted
              FosterCaregiverApproved:
                given:
                - e: Foster Caregiver/Foster Application Submitted
                when:
                - c: Admin/Approve Foster Caregiver
                then:
                - e: Admin/Foster Caregiver Approved
              DogPlacedInFoster:
                given:
                - e: Admin/Foster Caregiver Approved
                when:
                - c: Admin/Place Dog In Foster
                then:
                - e: Admin/Dog Placed In Foster
        """;

    /// <summary>The overrides the sample's batch 1 passed to the import and to <c>write-specs</c>, for the slices kept here.</summary>
    internal static readonly string[] FosteringADogOverrides =
    [
        "--starts-stream", "ApplyToFoster=FosterApplication",
        "--aggregate", "ApproveFosterCaregiver=FosterApplication",
        "--aggregate", "PlaceDogInFoster=FosterApplication",
    ];

    /// <summary>
    /// ShelterManagingListings, trimmed: a given-less append, a given-less view, two given/then examples with no
    /// command, an example another chapter already holds, and two folded Update Listing Status steps (GH-6077).
    /// </summary>
    internal const string ShelterManagingListings =
        """
        slices:
          TheShelterRescueOrgSigningUp:
            steps:
            - c: Admin/Create Shelter Account
            - e: Admin/Shelter Account Created
            - t: Shelter Staff/Add Listing
            - c: Shelter Staff/Add Dog Listing
              props:
                name: Biscuit
            - e: Shelter Staff/Dog Listing Added
              props:
                status: NotReadyYet
            tests:
              DogListingAdded:
                given:
                - e: Admin/Shelter Account Created
                when:
                - c: Shelter Staff/Add Dog Listing
                then:
                - e: Shelter Staff/Dog Listing Added
          ShelterManagingListings:
            steps:
            - v: Shelter Staff/Shelter Dog Listings
              props:
                dogListingId: dog_71
                name: Biscuit
            - t: Shelter Staff/Edit Listing
            - c: Shelter Staff/Edit Dog Listing
              props:
                significantChange: 'true'
            - e: Shelter Staff/Dog Listing Edited
              props:
                significantChange: 'true'
            - t: Shelter Staff/Remove Listing
            - c: Shelter Staff/Remove Dog Listing
            - e: Shelter Staff/Dog Listing Removed
            - t: Shelter Staff/Add Listing
            - c: Shelter Staff/Add Dog Listing
            - e: Shelter Staff/Dog Listing Added
              props:
                status: NotReadyYet
            - t: Shelter Staff/Update Listing Status
            - c: Shelter Staff/Update Listing Status
              props:
                status: Available | NotReadyYet | InFoster | PendingAdoption
            - e: Shelter Staff/Listing Status Updated
            - t: Shelter Staff/Status Change Blocked
            - c: Shelter Staff/Update Listing Status
              props:
                status: Adopted
            - e: 'Shelter Staff/Listing Status Update Blocked: Adopted Requires Approval'
            - e: Shelter Staff/Applications Cancelled For Removed Listing
            - e: Shelter Staff/Applicant Notified Of Listing Change
            tests:
              ShelterDogListings:
                then:
                - v: Shelter Staff/Shelter Dog Listings
              DogListingEdited:
                when:
                - c: Shelter Staff/Edit Dog Listing
                then:
                - e: Shelter Staff/Dog Listing Edited
              DogListingRemoved:
                when:
                - c: Shelter Staff/Remove Dog Listing
                then:
                - e: Shelter Staff/Dog Listing Removed
              DogListingAdded:
                when:
                - c: Shelter Staff/Add Dog Listing
                then:
                - e: Shelter Staff/Dog Listing Added
              ListingStatusUpdated:
                given:
                - e: Shelter Staff/Dog Listing Added
                when:
                - c: Shelter Staff/Update Listing Status
                then:
                - e: Shelter Staff/Listing Status Updated
              ListingStatusUpdateBlockedWhenTargetIsAdopted:
                given:
                - e: Shelter Staff/Dog Listing Added
                when:
                - c: Shelter Staff/Update Listing Status
                then:
                - e: 'Shelter Staff/Listing Status Update Blocked: Adopted Requires Approval'
              ApplicationsCancelledForRemovedListing:
                given:
                - e: Shelter Staff/Dog Listing Removed
                then:
                - e: Shelter Staff/Applications Cancelled For Removed Listing
              ApplicantNotifiedOfListingChange:
                given:
                - e: Shelter Staff/Dog Listing Edited
                then:
                - e: Shelter Staff/Applicant Notified Of Listing Change
        """;

    /// <summary>The overrides the sample's batch 2 passed for these two chapters.</summary>
    internal static readonly string[] ShelterManagingListingsOverrides =
    [
        "--starts-stream", "AddDogListing=DogListing",
        "--aggregate", "AddDogListing=Shelter",
        "--aggregate", "EditDogListing=DogListing",
        "--aggregate", "RemoveDogListing=DogListing",
        "--aggregate", "UpdateListingStatus=DogListing",
    ];

    /// <summary>A board imported as <c>write-specs</c> imports it: with the overrides, and strong-typed ids when asked.</summary>
    internal static (GeneratedSpecs Specs, CSharpModelWriter.Output Stubs) Write(string yaml, string[] flags, bool strongTypedIds = true,
        ActStyle acts = ActStyle.Board, CodeDeclarations? declared = null, Action<ImportedEventModel>? adjust = null)
    {
        var board = EmlangReader.Read(yaml);
        var overrides = new List<AggregateOverride>();
        for (var i = 0; i < flags.Length; i += 2)
        {
            overrides.Add(flags[i] == "--starts-stream" ? AggregateOverride.ParseStartsStream(flags[i + 1]) : AggregateOverride.Parse(flags[i + 1]));
        }

        var result = EmlangImport.ToCurated(board, "CritterCrush", "CritterCrush", overrides, []);
        var model = result.Model;
        adjust?.Invoke(model);
        var ids = strongTypedIds ? StrongTypedIds.For(model, CSharpModelWriter.StubNames(model)) : StrongTypedIds.None;
        var specs = EmlangSpecWriter.Write(result.Board ?? board, model, "CritterCrush", "CritterCrush.Specs", null, ids, acts, declared);
        return (specs, CSharpModelWriter.Write(model, "CritterCrush", specs.Additions, perChapter: true, ids));
    }
}
