namespace Wishlist.Domain.Entities;

/// <summary>
/// One invitation email a drawing organizer sent to an address they typed.
/// Kept for a day or two, to cap how many such emails one account can send
/// (see <c>DrawingParticipantPicker.MaxEmailInvitationsPerDay</c>). Stays when
/// the participant is removed, so removing and re-adding people doesn't reset it.
/// </summary>
public class DrawingInvitationEmail
{
    public Guid Id { get; set; }
    public Guid OrganizerId { get; set; }
    public DateTime SentAt { get; set; }
}
