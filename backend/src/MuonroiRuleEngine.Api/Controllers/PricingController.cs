using Microsoft.AspNetCore.Mvc;
using Muonroi.RuleEngine.Abstractions;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Pdf;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

[ApiController]
[Route("api")]
public sealed class PricingController(PricingService pricing, PdfDocumentService pdfDocs) : ControllerBase
{
    /// <summary>Price quote: run all pricing rules, return decision + trace. Persists audit.</summary>
    [HttpPost("pricing/quote")]
    public async Task<ActionResult<PricingResponse>> Quote([FromBody] PricingRequest request, CancellationToken ct)
    {
        try { return Ok((await pricing.EvaluateAsync(request, "quote", ct)).Response); }
        catch (UnknownTenantException ex) { return BadRequest(new { error = ex.Message }); }
    }

    /// <summary>Order evaluation: same engine, decision approve/review/reject.</summary>
    [HttpPost("orders/evaluate")]
    public async Task<ActionResult<PricingResponse>> EvaluateOrder([FromBody] PricingRequest request, CancellationToken ct)
    {
        try { return Ok((await pricing.EvaluateAsync(request, "order", ct)).Response); }
        catch (UnknownTenantException ex) { return BadRequest(new { error = ex.Message }); }
    }

    [HttpPost("pdf/invoice")]
    public Task<IActionResult> Invoice([FromBody] PricingRequest request, CancellationToken ct) =>
        PdfAsync(request, "invoice", pdfDocs.InvoiceAsync, ct);

    [HttpPost("pdf/quotation")]
    public Task<IActionResult> Quotation([FromBody] PricingRequest request, CancellationToken ct) =>
        PdfAsync(request, "quotation", pdfDocs.QuotationAsync, ct);

    [HttpPost("pdf/decision-report")]
    public Task<IActionResult> DecisionReport([FromBody] PricingRequest request, CancellationToken ct) =>
        PdfAsync(request, "decision-report", pdfDocs.DecisionReportAsync, ct);

    private async Task<IActionResult> PdfAsync(
        PricingRequest request, string kind,
        Func<PricingRequest, PricingResponse, ShopSettings, CancellationToken,
            Task<(byte[] Bytes, Muonroi.Pdf.Abstractions.PdfRenderResult Result)>> render,
        CancellationToken ct)
    {
        try
        {
            (PricingResponse response, ShopSettings shop) = await pricing.EvaluateAsync(request, kind, ct);
            (byte[] bytes, var result) = await render(request, response, shop, ct);
            Response.Headers["X-Pdf-Page-Count"] = result.PageCount.ToString();
            Response.Headers["X-Execution-Id"] = response.ExecutionId.ToString();
            return File(bytes, "application/pdf", $"{kind}-{response.ExecutionId.ToString("N")[..8]}.pdf");
        }
        catch (UnknownTenantException ex) { return BadRequest(new { error = ex.Message }); }
    }
}
