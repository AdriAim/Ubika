namespace VentaMap.Models;

public class PublicationPriceAlert
{
    public int Id { get; set; }
    public int PublicationId { get; set; }
    public Publication? Publication { get; set; }
    public int UserId { get; set; }
    public ApplicationUser? User { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
