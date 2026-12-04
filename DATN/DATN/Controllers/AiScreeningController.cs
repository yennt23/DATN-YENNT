using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using DATN.DTOs.Ai;
using DATN.Services.Interfaces;

namespace DATN.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize] // Sàng lọc CV chứa dữ liệu cá nhân → chỉ người đăng nhập, và chỉ HR/Admin (kiểm tra bên dưới)
public class AiScreeningController : ControllerBase
{
    /// <summary>Chỉ ADMIN, HR hoặc nhân viên thuộc phòng Nhân sự (HR_TEAM) được dùng chức năng sàng lọc</summary>
    private bool CanUseScreening()
    {
        var roles = User.FindAll(System.Security.Claims.ClaimTypes.Role).Select(r => r.Value.ToUpperInvariant()).ToList();
        if (roles.Contains("ADMIN") || roles.Contains("HR") || roles.Contains("HR_TEAM")) return true;
        return string.Equals(User.FindFirst("DepartmentCode")?.Value, "HR_TEAM", StringComparison.OrdinalIgnoreCase);
    }

    private IActionResult ForbiddenResult() =>
        StatusCode(403, new { success = false, message = "Chỉ HR/Admin được phép sàng lọc và xem hồ sơ ứng viên." });

    private readonly IAiScreeningService _aiScreeningService;
    private readonly ILogger<AiScreeningController> _logger;

    public AiScreeningController(
        IAiScreeningService aiScreeningService,
        ILogger<AiScreeningController> logger)
    {
        _aiScreeningService = aiScreeningService;
        _logger = logger;
    }

    /// <summary>
    /// Lấy danh sách chiến dịch tuyển dụng đang mở cho dropdown
    /// </summary>
    [HttpGet("campaigns")]
    public async Task<IActionResult> GetCampaigns()
    {
        if (!CanUseScreening()) return ForbiddenResult();
        try
        {
            var campaigns = await _aiScreeningService.GetActiveCampaignsAsync();
            return Ok(new { success = true, data = campaigns });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi lấy danh sách chiến dịch tuyển dụng");
            return StatusCode(500, new { success = false, message = "Không thể tải danh sách chiến dịch." });
        }
    }

    /// <summary>
    /// Bóc tách và chấm điểm hàng loạt file PDF CV bằng Gemini 2.5 Flash
    /// </summary>
    [HttpPost("batch-analyze")]
    [Consumes("multipart/form-data")]
    public async Task<IActionResult> BatchAnalyzeCvs(
        [FromForm] List<IFormFile> files,
        [FromForm] Guid jobId,
        [FromForm] int skillsWeight = 40,
        [FromForm] int experienceWeight = 30,
        [FromForm] int healthShiftWeight = 30)
    {
        if (!CanUseScreening()) return ForbiddenResult();
        if (files == null || !files.Any())
        {
            return BadRequest(new { success = false, message = "Vui lòng chọn ít nhất 1 file CV định dạng PDF." });
        }

        try
        {
            _logger.LogInformation("Bắt đầu AI Bulk Screening cho {Count} CVs. JobId: {JobId}", files.Count, jobId);

            var results = await _aiScreeningService.ScreenBulkCvsAsync(
                files,
                jobId,
                skillsWeight,
                experienceWeight,
                healthShiftWeight);

            return Ok(new
            {
                success = true,
                message = $"Đã phân tích và xếp hạng thành công {results.Count} hồ sơ ứng viên.",
                data = results,
                meta = new
                {
                    totalProcessed = results.Count,
                    topScore = results.FirstOrDefault()?.MatchingScore ?? 0,
                    averageScore = results.Any() ? (int)results.Average(r => r.MatchingScore) : 0,
                    qualifiedCount = results.Count(r => r.IsQualified)
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi trong quá trình AI Bulk Screening");
            return StatusCode(500, new { success = false, message = "Có lỗi xảy ra khi Gemini phân tích CV: " + ex.Message });
        }
    }

    /// <summary>
    /// Chuyển ứng viên đã sàng lọc trực tiếp sang Hồ sơ ứng tuyển
    /// </summary>
    [HttpPost("forward-to-manager")]
    public async Task<IActionResult> ForwardToManager([FromBody] ForwardToManagerRequestDto request)
    {
        if (!CanUseScreening()) return ForbiddenResult();
        if (request == null || (!request.CandidateIds.Any() && (request.Candidates == null || !request.Candidates.Any())))
        {
            return BadRequest(new { success = false, message = "Danh sách ứng viên không được để trống." });
        }

        // HR sửa điểm AI hoặc sửa thông tin bóc tách thì bắt buộc ghi lý do (phục vụ kiểm tra lại sau này)
        var missingReason = request.Candidates?.FirstOrDefault(c =>
            ((c.HrOverrideScore.HasValue && c.HrOverrideScore.Value != c.MatchingScore) || c.ContactEditedByHr)
            && string.IsNullOrWhiteSpace(c.HrReviewNote));
        if (missingReason != null)
        {
            return BadRequest(new { success = false, message = $"Hồ sơ \"{missingReason.FileName}\" đã được điều chỉnh nhưng chưa nhập lý do." });
        }
        if (request.Candidates?.Any(c => c.HrOverrideScore is < 0 or > 100) == true)
        {
            return BadRequest(new { success = false, message = "Điểm điều chỉnh phải nằm trong khoảng 0–100." });
        }

        var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                          ?? User.FindFirst("sub")?.Value;
        request.ReviewedBy = Guid.TryParse(userIdClaim, out var reviewerId) ? reviewerId : null;

        try
        {
            var count = request.Candidates?.Count ?? request.CandidateIds.Count;
            var success = await _aiScreeningService.ForwardCandidatesToManagerAsync(request);
            return Ok(new
            {
                success = true,
                message = $"Đã chuyển thành công {count} ứng viên trực tiếp vào danh sách Hồ sơ ứng tuyển."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi chuyển hồ sơ vào Hồ sơ ứng tuyển");
            return StatusCode(500, new { success = false, message = "Không thể chuyển hồ sơ: " + ex.Message });
        }
    }
}
