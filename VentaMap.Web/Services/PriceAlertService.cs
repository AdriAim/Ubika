using System.Globalization;
using System.Net;
using Microsoft.EntityFrameworkCore;
using VentaMap.Data;
using VentaMap.Models;

namespace VentaMap.Services;

public class PriceAlertService(VentaMapDbContext db, IEmailSender emailSender, IConfiguration configuration, ILogger<PriceAlertService> logger)
{
    public Task<bool> IsSubscribedAsync(int userId, int publicationId) =>
        db.PublicationPriceAlerts.AnyAsync(x => x.UserId == userId && x.PublicationId == publicationId);

    public async Task<bool> SubscribeAsync(int userId, int publicationId)
    {
        var publicationExists = await db.Publications.AnyAsync(x => x.Id == publicationId && x.IsActive && x.Status == PublicationStatus.Active);
        if (!publicationExists) return false;
        if (await IsSubscribedAsync(userId, publicationId)) return true;
        db.PublicationPriceAlerts.Add(new PublicationPriceAlert { UserId = userId, PublicationId = publicationId });
        await db.SaveChangesAsync();
        return true;
    }

    public async Task<(bool Found, bool IsSubscribed)> ToggleAsync(int userId, int publicationId)
    {
        var existing = await db.PublicationPriceAlerts
            .FirstOrDefaultAsync(x => x.UserId == userId && x.PublicationId == publicationId);
        if (existing is not null)
        {
            db.PublicationPriceAlerts.Remove(existing);
            await db.SaveChangesAsync();
            return (true, false);
        }

        var subscribed = await SubscribeAsync(userId, publicationId);
        return (subscribed, subscribed);
    }

    public async Task NotifyPriceReductionAsync(Publication publication, decimal previousPrice)
    {
        if (publication.Price >= previousPrice) return;
        var recipients = await db.PublicationPriceAlerts
            .Where(x => x.PublicationId == publication.Id && x.User != null && !string.IsNullOrWhiteSpace(x.User.Email))
            .Select(x => x.User!.Email)
            .Distinct()
            .ToListAsync();
        if (recipients.Count == 0) return;

        var culture = CultureInfo.GetCultureInfo("es-AR");
        var oldPrice = $"{publication.Currency} {previousPrice.ToString("N0", culture)}";
        var newPrice = $"{publication.Currency} {publication.Price.ToString("N0", culture)}";
        var baseUrl = (configuration["App:BaseUrl"] ?? "https://ventamap.com.ar").TrimEnd('/');
        var url = $"{baseUrl}/anuncio/{publication.Id}";
        var title = WebUtility.HtmlEncode(publication.Title);
        foreach (var recipient in recipients)
        {
            var html = $"<p>El precio de <strong>{title}</strong> bajó en VentaMap.</p><p>Antes: <s>{oldPrice}</s><br>Ahora: <strong>{newPrice}</strong></p><p><a href=\"{url}\">Ver anuncio</a></p>";
            var sent = await emailSender.SendAsync(recipient, $"Bajó el precio de {publication.Title}", html, $"El precio de {publication.Title} bajó de {oldPrice} a {newPrice}. Ver anuncio: {url}");
            if (!sent) logger.LogWarning("No se pudo enviar alerta de precio para el anuncio {PublicationId}.", publication.Id);
        }
    }
}
