using System.Text;
using Microsoft.AspNetCore.Mvc;

namespace CarLease.Api.Services;

public static class ReceiptHtmlResponse
{
    public static FileContentResult Create(HttpResponse response, string html, string bookingReference, bool download)
    {
        response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        response.Headers.XContentTypeOptions = "nosniff";
        var result = new FileContentResult(Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8");
        if (download) result.FileDownloadName = $"receipt-{bookingReference}.html";
        return result;
    }
}
