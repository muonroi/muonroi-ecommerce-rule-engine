using Microsoft.AspNetCore.Mvc;
using Muonroi.Pdf.Export;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Pdf;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Order documents on the new Muonroi.Pdf core (core-demo-b): master-detail
/// invoice PDF (grouped lines, subtotals, grand total), the same invoice
/// exported to Excel/Word, and a fillable AcroForm confirmation form.
/// Body is the same PricingRequest the Studio PDF preview sends; pricing is
/// evaluated against the caller's own shop (TenantScope) without persisting
/// audit, exactly like pdf-templates/preview.
/// </summary>
[ApiController]
[Route("api/studio/pdf-documents")]
public sealed class PdfDocumentsController(
    AppDbContext db,
    PricingService pricing,
    OrderDocumentService documents,
    TenantScope tenantScope) : ControllerBase
{
    /// <summary>Hoá đơn master-detail: dòng hàng lặp, nhóm theo danh mục, tổng phụ + tổng cuối.</summary>
    [HttpPost("invoice")]
    public Task<IActionResult> Invoice([FromBody] PricingRequest request, CancellationToken ct) =>
        RenderAsync(request, async (req, res, shop) =>
        {
            (byte[] bytes, var result) = await documents.InvoicePdfAsync(req, res, shop, ct);
            Response.Headers["X-Pdf-Page-Count"] = result.PageCount.ToString();
            return File(bytes, "application/pdf", $"hoa-don-{OrderDocumentService.InvoiceNo(res)}.pdf");
        }, ct);

    /// <summary>Xuất hoá đơn ra Excel (.xlsx) từ cùng mẫu/đơn.</summary>
    [HttpPost("invoice/excel")]
    public Task<IActionResult> InvoiceExcel([FromBody] PricingRequest request, CancellationToken ct) =>
        ExportAsync(request, DocumentExportFormat.Xlsx, ct);

    /// <summary>Xuất hoá đơn ra Word (.docx) từ cùng mẫu/đơn.</summary>
    [HttpPost("invoice/word")]
    public Task<IActionResult> InvoiceWord([FromBody] PricingRequest request, CancellationToken ct) =>
        ExportAsync(request, DocumentExportFormat.Docx, ct);

    /// <summary>Phiếu xác nhận đơn điền được (AcroForm: ô chữ, ô tick, danh sách chọn).</summary>
    [HttpPost("form")]
    public Task<IActionResult> Form([FromBody] PricingRequest request, CancellationToken ct) =>
        RenderAsync(request, async (req, res, shop) =>
        {
            (byte[] bytes, var result) = await documents.FillableFormPdfAsync(req, res, shop, ct);
            Response.Headers["X-Pdf-Page-Count"] = result.PageCount.ToString();
            return File(bytes, "application/pdf",
                $"phieu-xac-nhan-{OrderDocumentService.InvoiceNo(res)}.pdf");
        }, ct);

    private Task<IActionResult> ExportAsync(
        PricingRequest request, DocumentExportFormat format, CancellationToken ct) =>
        RenderAsync(request, async (req, res, shop) =>
        {
            (byte[] bytes, DocumentExportResult meta) =
                await documents.InvoiceExportAsync(req, res, shop, format, ct);
            Response.Headers["X-Export-Rows"] = meta.DataRowCount.ToString();
            return File(bytes, meta.ContentType,
                $"hoa-don-{OrderDocumentService.InvoiceNo(res)}{meta.FileExtension}");
        }, ct);

    private async Task<IActionResult> RenderAsync(
        PricingRequest request,
        Func<PricingRequest, PricingResponse, ShopSettings, Task<IActionResult>> render,
        CancellationToken ct)
    {
        if (request.Items.Count == 0)
            return BadRequest(new { error = "Đơn hàng chưa có mặt hàng nào để xuất hoá đơn." });
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, request.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        request.TenantId = scope.TenantId!;
        try
        {
            (PricingResponse response, ShopSettings shop) =
                await pricing.EvaluateAsync(request, "studio-pdf-documents", ct, persistAudit: false);
            Response.Headers["X-Execution-Id"] = response.ExecutionId.ToString();
            return await render(request, response, shop);
        }
        catch (UnknownTenantException ex) { return BadRequest(new { error = ex.Message }); }
    }
}
