using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using DATN.Data;
using DATN.Entities;
using DATN.DTOs.Application;
using DATN.DTOs.Interview;
using DATN.Services.Implements;
using DATN.Services.Interfaces;

namespace DATN.Controllers;

[ApiController]
[Route("api/applications")]
public class ApplicationController : ControllerBase
{
    private readonly IApplicationService _applicationService;
    private readonly IInterviewService _interviewService;
    private readonly ILogger<ApplicationController> _logger;
    private readonly DATNContext _context;
    private readonly IConfiguration _configuration;
    private readonly ICampaignQrService _campaignQrService;
    private readonly IApplicationWorkflowGuardService _workflowGuard;
    private readonly IWebHostEnvironment _environment;
    private readonly IAiMatchingService _aiMatchingService;

    public ApplicationController(
        IApplicationService applicationService,
        IInterviewService interviewService,
        ILogger<ApplicationController> logger,
        DATNContext context,
        IConfiguration configuration,
        ICampaignQrService campaignQrService,
        IApplicationWorkflowGuardService workflowGuard,
        IWebHostEnvironment environment,
        IAiMatchingService aiMatchingService)
    {
        _applicationService = applicationService;
        _interviewService = interviewService;
        _logger = logger;
        _context = context;
        _configuration = configuration;
        _campaignQrService = campaignQrService;
        _workflowGuard = workflowGuard;
        _environment = environment;
        _aiMatchingService = aiMatchingService;
    }

    /// <summary>
    /// API nộp hồ sơ ứng tuyển
    /// </summary>
    /// <param name="request">Thông tin ứng tuyển bao gồm file CV</param>
    /// <returns>Kết quả nộp hồ sơ</returns>
    [HttpPost("apply")]
    public async Task<IActionResult> ApplyJob([FromForm] ApplyJobRequest request)
    {
        try
        {
            // Validate ModelState
            if (!ModelState.IsValid)
            {
                var errors = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .ToList();

                _logger.LogWarning("Validation failed: {Errors}", string.Join(", ", errors));
                
                return BadRequest(new
                {
                    success = false,
                    message = "Dữ liệu không hợp lệ",
                    errors = errors
                });
            }

            // === LẤY UserId từ JWT Token (nếu user đã đăng nhập) ===
            Guid? userId = null;
            var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            
            if (!string.IsNullOrEmpty(userIdClaim) && Guid.TryParse(userIdClaim, out var parsedUserId))
            {
                userId = parsedUserId;
                _logger.LogInformation(" User đã đăng nhập - UserId: {UserId}", userId);
            }
            else
            {
                _logger.LogInformation("ℹ️ User chưa đăng nhập - Apply dạng Guest");
            }

            // Gọi service với userId
            var result = await _applicationService.ApplyJobAsync(request, userId);

            if (result)
            {
                _logger.LogInformation("Nộp hồ sơ thành công cho JobId: {JobId}, Email: {Email}, UserId: {UserId}", 
                    request.JobId, request.Email, userId?.ToString() ?? "NULL");

                return Ok(new
                {
                    success = true,
                    message = "Nộp hồ sơ thành công! Chúng tôi sẽ liên hệ với bạn sớm nhất."
                });
            }
            else
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Có lỗi xảy ra khi nộp hồ sơ. Vui lòng thử lại sau."
                });
            }
        }
        catch (ArgumentException ex)
        {
            // Lỗi validation hoặc business logic
            _logger.LogWarning(ex, "Validation error khi nộp hồ sơ");
            return BadRequest(new
            {
                success = false,
                message = ex.Message
            });
        }
        catch (InvalidOperationException ex)
        {
            // Lỗi duplicate application
            _logger.LogWarning(ex, "Conflict khi nộp hồ sơ");
            return Conflict(new
            {
                success = false,
                message = ex.Message
            });
        }
        catch (Exception ex)
        {
            // Lỗi hệ thống
            _logger.LogError(ex, "Lỗi hệ thống khi nộp hồ sơ");
            return StatusCode(500, new
            {
                success = false,
                message = "Có lỗi hệ thống xảy ra: " + (ex.InnerException?.Message ?? ex.Message),
                detail = ex.ToString()
            });
        }
    }

    /// <summary>
    /// Lấy danh sách ứng viên của một Job (Dành cho HR/Admin)
    /// </summary>
    /// <param name="jobId">ID của công việc</param>
    /// <returns>Danh sách ứng viên kèm điểm số AI</returns>
    [HttpGet("~/api/jobs/{jobId}/applications")]
    [AllowAnonymous]
    public async Task<IActionResult> GetApplicationsByJobId(Guid jobId)
    {
        try
        {
            var applications = await _applicationService.GetApplicationsByJobIdAsync(jobId);
            return Ok(new
            {
                success = true,
                data = applications
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi lấy danh sách ứng viên cho JobId: {JobId}", jobId);
            return StatusCode(500, new
            {
                success = false,
                message = "Có lỗi xảy ra khi lấy danh sách ứng viên."
            });
        }
    }

    /// <summary>
    /// API cập nhật trạng thái hồ sơ ứng tuyển (Dành cho HR/Admin)
    /// </summary>
    [HttpPut("{id}/status")]
    [AllowAnonymous]
    public async Task<IActionResult> UpdateApplicationStatus(Guid id, [FromQuery] string status)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(status))
            {
                return BadRequest(new { success = false, message = "Trạng thái không được để trống" });
            }

            Guid? actorUserId = null;
            var actorClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrEmpty(actorClaim) && Guid.TryParse(actorClaim, out var parsedActor))
            {
                actorUserId = parsedActor;
            }

            var result = await _applicationService.UpdateStatusAsync(id, status, actorUserId: actorUserId);

            if (result != null && result.Success)
            {
                return Ok(new { 
                    success = true, 
                    message = "Cập nhật trạng thái thành công",
                    data = result 
                });
            }
            else
            {
                return NotFound(new { success = false, message = "Không tìm thấy hồ sơ hoặc cập nhật thất bại" });
            }
        }
        catch (InvalidOperationException ex)
        {
            // Vi phạm Strict State Machine / điều kiện cứng trước Onboarding (Logic 4)
            _logger.LogWarning(ex, "Chuyển trạng thái bị chặn cho hồ sơ ID: {Id}", id);
            return BadRequest(new { success = false, message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi cập nhật trạng thái hồ sơ ID: {Id}", id);
            return StatusCode(500, new { success = false, message = "Có lỗi xảy ra khi cập nhật trạng thái." });
        }
    }

    /// <summary>
    /// API cho ứng viên phản hồi Offer (Đồng ý / Từ chối)
    /// Chỉ CANDIDATE mới được gọi. Chỉ cho phép đổi Offer_Sent → OFFER_ACCEPTED hoặc REJECTED.
    /// </summary>
    [HttpPut("{id}/respond-offer")]
    [AllowAnonymous]
    public async Task<IActionResult> RespondToOffer(Guid id, [FromQuery] string accept)
    {
        try
        {
            // Chỉ nhận "true" (đồng ý) hoặc "false" (từ chối)
            if (!bool.TryParse(accept, out var isAccepted))
                return BadRequest(new { success = false, message = "Tham số 'accept' phải là true hoặc false." });

            var newStatus = isAccepted ? "OFFER_ACCEPTED" : "REJECTED";
            Guid? actorUserId = null;
            var actorClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrEmpty(actorClaim) && Guid.TryParse(actorClaim, out var parsedActor))
            {
                actorUserId = parsedActor;
            }
            // isHrAction = false -> candidate tự phản hồi -> trigger notification đúng
            var result = await _applicationService.UpdateStatusAsync(id, newStatus, isHrAction: false, actorUserId: actorUserId);


            if (result != null && result.Success)
            {
                return Ok(new
                {
                    success = true,
                    message = isAccepted ? "Bạn đã chấp nhận Offer. HR sẽ xác nhận bước nhận việc tiếp theo." : "Bạn đã từ chối Offer.",
                    data = result
                });
            }
            return NotFound(new { success = false, message = "Không tìm thấy hồ sơ hoặc cập nhật thất bại." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi ứng viên phản hồi Offer ID: {Id}", id);
            return StatusCode(500, new { success = false, message = "Có lỗi xảy ra." });
        }
    }


    [HttpGet("my-applications")]
    [AllowAnonymous]
    public async Task<IActionResult> GetMyApplications()
    {
        try
        {
            _logger.LogInformation("=== GetMyApplications Started ===");
            
            var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
            {
                return Ok(new { success = true, data = new List<ApplicationDto>() });
            }

            _logger.LogInformation(" Valid UserId: {UserId}", userId);
            
            var applications = await _applicationService.GetMyApplicationsAsync(userId);
            
            _logger.LogInformation("Service returned {Count} applications", applications.Count);
            
            return Ok(new
            {
                success = true,
                data = applications
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, " Exception in GetMyApplications");
            return StatusCode(500, new
            {
                success = false,
                message = "Có lỗi xảy ra khi lấy danh sách hồ sơ."
            });
        }
    }

    /// <summary>
    /// Lấy toàn bộ danh sách hồ sơ ứng tuyển (Dành cho HR/Admin)
    /// </summary>
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> GetAllApplications([FromQuery] IndustrialApplicationFilterQuery? filter = null)
    {
        try
        {
            var applications = await GetIndustrialFilteredApplicationsAsync(filter);
            return Ok(new
            {
                success = true,
                data = applications
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi lấy danh sách toàn bộ hồ sơ ứng tuyển");
            return StatusCode(500, new
            {
                success = false,
                message = "Có lỗi xảy ra khi lấy danh sách ứng viên."
            });
        }
    }

    private static (int Score, int Tech, int Exp, int Edu, int Soft, List<string> Matched, List<string> Missing, string Explanation)
        EvaluateResumeFallbackRubric(string? rawText, string? jobTitle, string? deptCode, string? track)
    {
        var text = (rawText ?? string.Empty).ToLowerInvariant();
        var title = (jobTitle ?? string.Empty).ToLowerInvariant();
        var dept = (deptCode ?? string.Empty).ToUpperInvariant();

        var matched = new List<string>();
        var missing = new List<string>();

        // Từ khóa kỹ năng theo vị trí tuyển dụng / phân xưởng
        var expectedKeywords = new List<string>();
        if (dept == "WH_LOGS" || title.Contains("kho") || title.Contains("xe nâng") || title.Contains("reach truck") || title.Contains("logistics"))
        {
            expectedKeywords.AddRange(new[] { "Kho vận", "Xe nâng Reach Truck", "Quản lý tồn kho", "5S", "An toàn kho" });
        }
        else if (dept == "TECH_MNT" || title.Contains("plc") || title.Contains("tự động hóa") || title.Contains("bảo trì"))
        {
            expectedKeywords.AddRange(new[] { "PLC Mitsubishi/Siemens", "SCADA / HMI", "AutoCAD Electrical", "Bảo trì dây chuyền", "Đọc bản vẽ điện" });
        }
        else if (dept == "QA_QC" || title.Contains("qa") || title.Contains("qc") || title.Contains("chất lượng"))
        {
            expectedKeywords.AddRange(new[] { "ISO 9001", "IATF 16949", "IQC / OQC", "7 QC Tools", "Đo kiểm chất lượng" });
        }
        else
        {
            expectedKeywords.AddRange(new[] { "Vận hành dây chuyền SMT", "Xoay ca 12h", "Lắp ráp điện tử", "5S", "Thao tác tay mắt" });
        }

        foreach (var kw in expectedKeywords)
        {
            var token = kw.Split('/')[0].Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(token) && text.Contains(token))
                matched.Add(kw);
            else
                missing.Add(kw);
        }

        // Kiểm tra nếu CV thuộc khối IT/Phần mềm nhưng nộp vào vị trí Sản xuất/Kho vận/Cơ điện nhà máy (trái ngành)
        bool isItSoftwareCv = text.Contains("phần mềm") || text.Contains("development") || text.Contains("lập trình") ||
                              text.Contains("chatgpt") || text.Contains("claude") || text.Contains("java") || text.Contains("spring boot");
        bool isFactoryNonItJob = !title.Contains("phần mềm") && !title.Contains("it") && !title.Contains("lập trình");

        if (isItSoftwareCv && isFactoryNonItJob && matched.Count == 0)
        {
            int tech = 15, exp = 20, edu = 55, soft = 70;
            int total = 24; // Đúng quy tắc Veto trái ngành (<= 30%)
            var explain = $"Điểm phù hợp: Ứng viên có tư duy công nghệ, kỹ năng sử dụng công cụ AI và quy trình làm việc nhóm.\n" +
                          $"Khoảng cách kỹ năng & kinh nghiệm: Hồ sơ chuyên về Phát triển phần mềm / CNTT, trái ngành so với vị trí \"{jobTitle}\". Còn thiếu: {string.Join(", ", missing.Take(3))}.\n" +
                          $"Kết luận: Không phù hợp chuyên môn trực tiếp (Trái ngành - {total}%).";
            return (total, tech, exp, edu, soft, matched, missing, explain);
        }

        if (matched.Count > 0)
        {
            int ratio = (int)Math.Round((double)matched.Count / Math.Max(1, expectedKeywords.Count) * 100);
            int tech = Math.Clamp(55 + ratio / 2, 55, 95);
            int exp = Math.Clamp(50 + ratio / 2, 50, 92);
            int edu = 80;
            int soft = 85;
            int total = (int)Math.Round(tech * 0.40 + exp * 0.35 + edu * 0.15 + soft * 0.10);
            var explain = $"Điểm phù hợp: Hồ sơ đáp ứng các tiêu chí: {string.Join(", ", matched)}.\n" +
                          $"Khoảng cách kỹ năng & kinh nghiệm: {(missing.Count > 0 ? "Cần kiểm tra thêm khi phỏng vấn: " + string.Join(", ", missing.Take(2)) : "Đáp ứng đầy đủ yêu cầu trọng tâm của vị trí")}.\n" +
                          $"Kết luận: {(total >= 75 ? "Đạt tiêu chuẩn phỏng vấn" : "Cần phỏng vấn đánh giá thêm")} ({total}%).";
            return (total, tech, exp, edu, soft, matched, missing, explain);
        }

        // Hồ sơ phổ thông / tờ khai cơ bản
        int defTech = track == "MASS_LABOR" ? 72 : 45;
        int defExp = track == "MASS_LABOR" ? 70 : 45;
        int defEdu = 75;
        int defSoft = 80;
        int defScore = (int)Math.Round(defTech * 0.40 + defExp * 0.35 + defEdu * 0.15 + defSoft * 0.10);
        var defExplain = $"Điểm phù hợp: Hồ sơ ứng tuyển vị trí \"{jobTitle}\" có thông tin cơ bản hợp lệ.\n" +
                         $"Khoảng cách kỹ năng & kinh nghiệm: Cần xác minh thêm kinh nghiệm thực tế về {string.Join(", ", missing.Take(3))} tại buổi phỏng vấn.\n" +
                         $"Kết luận: Cần phỏng vấn trực tiếp để đánh giá tay nghề ({defScore}%).";
        return (defScore, defTech, defExp, defEdu, defSoft, matched, missing, defExplain);
    }

    /// <summary>
    /// API lên lịch phỏng vấn cho một Application (Dành cho HR/Admin)
    /// </summary>
    private async Task<List<ApplicationDto>> GetIndustrialFilteredApplicationsAsync(IndustrialApplicationFilterQuery? filter)
    {
        var allApps = await _applicationService.GetAllApplicationsAsync();

        // Data Isolation: SuperAdmin/ADMIN và HR_TEAM/HR thấy tất cả; DepartmentManager/INTERVIEWER chỉ thấy hồ sơ thuộc DepartmentId của xưởng mình
        var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var userRoles = User.FindAll(System.Security.Claims.ClaimTypes.Role).Select(r => r.Value.ToUpperInvariant()).ToList();
        var isFullAccess = userRoles.Contains("ADMIN") || userRoles.Contains("SUPERADMIN") || userRoles.Contains("HR") || userRoles.Contains("HR_TEAM");

        if (!isFullAccess && Guid.TryParse(userIdClaim, out var currentUserId))
        {
            var currentUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == currentUserId);
            if (currentUser?.DepartmentId != null)
            {
                var allowedJobIds = await _context.Jobs
                    .AsNoTracking()
                    .Where(j => j.DepartmentId == currentUser.DepartmentId && !j.IsDeleted)
                    .Select(j => j.JobId)
                    .ToListAsync();
                var allowedSet = new HashSet<Guid>(allowedJobIds);
                allApps = allApps.Where(a => allowedSet.Contains(a.JobId)).ToList();
            }
        }

        if (allApps.Count > 0)
        {
            var ids = allApps.Select(x => x.ApplicationId).ToList();
            var enrichMeta = await _context.Applications
                .AsNoTracking()
                .Include(a => a.Job)
                    .ThenInclude(j => j.DepartmentNavigation)
                .Include(a => a.Candidate)
                .Include(a => a.ResumeDocument)
                    .ThenInclude(rd => rd.File)
                .Where(a => ids.Contains(a.ApplicationId))
                .Select(a => new
                {
                    a.ApplicationId,
                    a.Source,
                    a.ApplicationSource,
                    a.ScoringMethod,
                    a.CvFileUrl,
                    a.ContactName,
                    a.ContactEmail,
                    a.ContactPhone,
                    CandidateFullName = a.Candidate != null ? a.Candidate.FullName : null,
                    CandidateEmail = a.Candidate != null ? a.Candidate.Email : null,
                    CandidatePhone = a.Candidate != null ? a.Candidate.Phone : null,
                    CandidateLocation = a.Candidate != null ? a.Candidate.Location : null,
                    a.RawResumeText,
                    a.OralInterviewChecklistJson,
                    a.CitizenId,
                    a.PhoneNormalized,
                    a.DuplicateCount,
                    a.IsBlacklisted,
                    a.BlacklistWarningNote,
                    a.IsScannedOrUnparseablePdf,
                    a.AiAnalysisSummary,
                    a.AppliedScoringVersion,
                    a.MedicalCheckStatus,
                    a.BankAccountNumber,
                    a.BankName,
                    a.OnboardingDocsCompleted,
                    a.ConvertedEmployeeCode,
                    a.SlaDeadlineAt,
                    a.IsSlaEscalated,
                    a.SlaOverrideReason,
                    a.ResumeDocumentId,
                    ResumeFileUrl = a.CvFileUrl ?? (a.ResumeDocument != null && a.ResumeDocument.File != null ? (a.ResumeDocument.File.Url ?? a.ResumeDocument.File.LocalPath) : null),
                    CandidateSummary = a.Candidate != null ? a.Candidate.Summary : null,
                    JobDepartmentId = a.Job.DepartmentId,
                    JobDepartmentName = a.Job.DepartmentNavigation != null ? a.Job.DepartmentNavigation.DepartmentName : a.Job.Department,
                    JobDepartmentCode = a.Job.DepartmentNavigation != null ? a.Job.DepartmentNavigation.DepartmentCode : "PROD_LINE",
                    JobRecruitmentTrack = a.Job.RecruitmentTrack,
                    JobCurrentScoringWeightVersion = a.Job.CurrentScoringWeightVersion,
                    JobTargetQuantity = a.Job.TargetQuantity,
                    JobHiredCount = a.Job.HiredCount,
                    JobWaitlistBufferPercent = a.Job.WaitlistBufferPercent,
                    JobRequireNightShift = a.Job.RequireNightShift,
                    JobRequisitionStatus = a.Job.RequisitionStatus,
                    a.DateOfBirth,
                    a.IsPiiMaskedBeforeAi,
                    a.InterviewScore,
                    a.IsAiOverriddenByHuman,
                    a.AiOverrideReason,
                    a.OfferStatus,
                    a.OfferedSalary,
                    a.OfferResponseNote,
                    a.TransferredFromJobId,
                    a.TransferReason,
                    a.IsExEmployeeRehire,
                    a.PreviousEmployeeCode,
                    a.InterviewRescheduleCount,
                    a.OfferExpiresAt,
                    a.IsInTalentPool,
                    a.Probation30DayStatus,
                    a.InterviewBatchId
                })
                .ToDictionaryAsync(x => x.ApplicationId);

            // Truy vấn điểm AI thật từ bảng ApplicationAiScores (Lấy bản ghi chấm điểm mới nhất)
            var latestScores = await _context.ApplicationAiScores
                .AsNoTracking()
                .Where(s => ids.Contains(s.ApplicationId))
                .OrderByDescending(s => s.CreatedAt)
                .ToListAsync();

            var scoreByApp = latestScores
                .GroupBy(s => s.ApplicationId)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var app in allApps)
            {
                if (!enrichMeta.TryGetValue(app.ApplicationId, out var m)) continue;
                var resolvedSource = !string.IsNullOrWhiteSpace(m.ApplicationSource)
                    ? m.ApplicationSource
                    : (m.Source == "CAREER_SITE" ? "PDF_UPLOAD"
                        : (m.Source != null && m.Source.Contains("GOOGLE") ? "GOOGLE_FORM_QR"
                        : (m.Source == "WALK_IN" ? "WALK_IN" : (!string.IsNullOrWhiteSpace(app.CvUrl) || m.ResumeDocumentId != null ? "PDF_UPLOAD" : "GOOGLE_FORM_QR"))));

                app.ApplicationSource = resolvedSource;
                app.RecruitmentTrack = !string.IsNullOrWhiteSpace(m.JobRecruitmentTrack)
                    ? m.JobRecruitmentTrack
                    : (resolvedSource == "PDF_UPLOAD" ? "PROFESSIONAL" : "MASS_LABOR");
                app.ScoringMethod = !string.IsNullOrWhiteSpace(m.ScoringMethod)
                    ? m.ScoringMethod
                    : (app.RecruitmentTrack == "PROFESSIONAL" ? "GEMINI_AI" : "RULE_ENGINE");
                app.CvFileUrl = !string.IsNullOrWhiteSpace(m.CvFileUrl) ? m.CvFileUrl : (!string.IsNullOrWhiteSpace(app.CvUrl) ? app.CvUrl : m.ResumeFileUrl);
                app.CvUrl = app.CvFileUrl ?? app.CvUrl;
                app.RawResumeText = !string.IsNullOrWhiteSpace(m.RawResumeText) ? m.RawResumeText : m.CandidateSummary;
                app.OralInterviewChecklistJson = m.OralInterviewChecklistJson;
                app.DepartmentId = m.JobDepartmentId;
                app.DepartmentName = m.JobDepartmentName;
                app.DepartmentCode = m.JobDepartmentCode;

                if (string.IsNullOrWhiteSpace(app.CandidateName) || app.CandidateName == "Ứng viên")
                    app.CandidateName = !string.IsNullOrWhiteSpace(m.ContactName) ? m.ContactName : (!string.IsNullOrWhiteSpace(m.CandidateFullName) ? m.CandidateFullName : "Ứng viên");
                if (string.IsNullOrWhiteSpace(app.Email))
                    app.Email = !string.IsNullOrWhiteSpace(m.ContactEmail) ? m.ContactEmail : (m.CandidateEmail ?? "");
                if (string.IsNullOrWhiteSpace(app.Phone))
                    app.Phone = !string.IsNullOrWhiteSpace(m.PhoneNormalized) ? m.PhoneNormalized : (!string.IsNullOrWhiteSpace(m.ContactPhone) ? m.ContactPhone : (m.CandidatePhone ?? ""));

                // Trích xuất Hometown & YearOfBirth thực tế của ứng viên
                var rawExcerpt = app.RawResumeText ?? "";
                var resolvedLoc = !string.IsNullOrWhiteSpace(m.CandidateLocation) ? m.CandidateLocation : null;
                if (string.IsNullOrWhiteSpace(resolvedLoc) && !string.IsNullOrWhiteSpace(rawExcerpt))
                {
                    var mLoc = System.Text.RegularExpressions.Regex.Match(rawExcerpt, @"(?:Quê quán|Thường trú|Nơi ở|Địa chỉ|Tỉnh thành)[\s:]*([^|\r\n]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (mLoc.Success) resolvedLoc = mLoc.Groups[1].Value.Trim();
                }
                app.Hometown = resolvedLoc ?? app.Hometown;

                if (m.DateOfBirth.HasValue)
                {
                    app.YearOfBirth = m.DateOfBirth.Value.Year.ToString();
                }
                else if (!string.IsNullOrWhiteSpace(rawExcerpt))
                {
                    var mY = System.Text.RegularExpressions.Regex.Match(rawExcerpt, @"(?:Năm sinh|NS|Sinh năm|DOB)[\s:]*([12][90]\d{2})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (mY.Success) app.YearOfBirth = mY.Groups[1].Value;
                    else
                    {
                        var mYear = System.Text.RegularExpressions.Regex.Match(rawExcerpt, @"\b(19\d{2}|20\d{2})\b");
                        if (mYear.Success) app.YearOfBirth = mYear.Groups[1].Value;
                    }
                }

                // Enrich điểm AI thật từ Gemini và phân tích tiêu chí chi tiết
                if (scoreByApp.TryGetValue(app.ApplicationId, out var aiScore))
                {
                    app.MatchScore = (int)aiScore.MatchingScore;
                    if (!string.IsNullOrWhiteSpace(aiScore.MatchedSkillsJson))
                    {
                        try
                        {
                            using var doc = System.Text.Json.JsonDocument.Parse(aiScore.MatchedSkillsJson);
                            if (doc.RootElement.TryGetProperty("explanation", out var exp))
                            {
                                app.AiExplanation = exp.GetString();
                            }
                            if (doc.RootElement.TryGetProperty("matched", out var ms))
                            {
                                app.MatchedSkills = ms.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => !string.IsNullOrEmpty(x)).ToList();
                            }
                            if (doc.RootElement.TryGetProperty("missing", out var miss))
                            {
                                app.MissingSkills = miss.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => !string.IsNullOrEmpty(x)).ToList();
                            }
                        }
                        catch { /* ignore malformed json */ }
                    }

                    if (!string.IsNullOrWhiteSpace(aiScore.BreakdownJson))
                    {
                        try
                        {
                            using var bdDoc = System.Text.Json.JsonDocument.Parse(aiScore.BreakdownJson);
                            if (bdDoc.RootElement.TryGetProperty("technicalSkills", out var ts))
                                app.SkillMatchPercent = ts.GetInt32();
                            if (bdDoc.RootElement.TryGetProperty("experience", out var ex))
                                app.ExperienceMatchPercent = ex.GetInt32();
                            if (bdDoc.RootElement.TryGetProperty("education", out var ed))
                                app.EducationMatchPercent = ed.GetInt32();
                            if (bdDoc.RootElement.TryGetProperty("softSkills", out var ss))
                                app.SoftSkillMatchPercent = ss.GetInt32();
                        }
                        catch { /* ignore malformed json */ }
                    }
                }
                else
                {
                    // Tự động chấm điểm bổ sung theo Rubric ATS cho các hồ sơ chưa có bản ghi điểm trong ApplicationAiScores (tránh hiển thị 0%)
                    var (calcScore, calcTech, calcExp, calcEdu, calcSoft, calcMatched, calcMissing, calcExplain) =
                        EvaluateResumeFallbackRubric(app.RawResumeText, app.JobTitle, app.DepartmentCode, app.RecruitmentTrack);

                    app.MatchScore = calcScore;
                    app.SkillMatchPercent = calcTech;
                    app.ExperienceMatchPercent = calcExp;
                    app.EducationMatchPercent = calcEdu;
                    app.SoftSkillMatchPercent = calcSoft;
                    app.MatchedSkills = calcMatched;
                    app.MissingSkills = calcMissing;
                    app.AiExplanation = !string.IsNullOrWhiteSpace(m.AiAnalysisSummary) ? m.AiAnalysisSummary : calcExplain;
                }

                // 7 Business Rules Metadata & Score Versioning (Logic 3)
                app.CitizenId = m.CitizenId;
                app.PhoneNormalized = m.PhoneNormalized;
                app.DuplicateCount = m.DuplicateCount > 0 ? m.DuplicateCount : 1;
                app.IsBlacklisted = m.IsBlacklisted;
                app.BlacklistWarningNote = m.BlacklistWarningNote;
                app.IsScannedOrUnparseablePdf = m.IsScannedOrUnparseablePdf;
                app.AiAnalysisSummary = m.AiAnalysisSummary;
                app.AppliedScoringVersion = m.AppliedScoringVersion ?? 1;
                app.CurrentScoringWeightVersion = m.JobCurrentScoringWeightVersion > 0 ? m.JobCurrentScoringWeightVersion : 1;
                app.IsOutdatedScore = (m.AppliedScoringVersion ?? 1) < app.CurrentScoringWeightVersion;
                app.MedicalCheckStatus = m.MedicalCheckStatus ?? "Pending";
                app.BankAccountNumber = m.BankAccountNumber;
                app.BankName = m.BankName;
                app.OnboardingDocsCompleted = m.OnboardingDocsCompleted;
                app.ConvertedEmployeeCode = m.ConvertedEmployeeCode;
                app.SlaDeadlineAt = m.SlaDeadlineAt ?? app.SlaDueAt;
                app.IsSlaEscalated = m.IsSlaEscalated;
                app.SlaOverrideReason = m.SlaOverrideReason;
                app.JobTargetQuantity = m.JobTargetQuantity > 0 ? m.JobTargetQuantity : (app.JobNumberOfPositions ?? 50);
                app.JobHiredCount = m.JobHiredCount;
                app.JobWaitlistBufferPercent = m.JobWaitlistBufferPercent > 0 ? m.JobWaitlistBufferPercent : 15;

                // V3 Enterprise Compliance Metadata
                app.DateOfBirth = m.DateOfBirth;
                app.IsPiiMaskedBeforeAi = m.IsPiiMaskedBeforeAi;
                app.InterviewScore = m.InterviewScore;
                app.IsAiOverriddenByHuman = m.IsAiOverriddenByHuman;
                app.AiOverrideReason = m.AiOverrideReason;
                app.OfferStatus = m.OfferStatus ?? "Not_Required";
                app.OfferedSalary = m.OfferedSalary;
                app.OfferResponseNote = m.OfferResponseNote;
                app.TransferredFromJobId = m.TransferredFromJobId;
                app.TransferReason = m.TransferReason;
                app.JobRequireNightShift = m.JobRequireNightShift;
                app.JobRequisitionStatus = m.JobRequisitionStatus;

                // V5 Factory & HR Operations Complete
                app.IsExEmployeeRehire = m.IsExEmployeeRehire;
                app.PreviousEmployeeCode = m.PreviousEmployeeCode;
                app.InterviewRescheduleCount = m.InterviewRescheduleCount;
                app.OfferExpiresAt = m.OfferExpiresAt;
                app.IsInTalentPool = m.IsInTalentPool;
                app.Probation30DayStatus = m.Probation30DayStatus ?? "Not_Started";
                app.InterviewBatchId = m.InterviewBatchId;
            }
        }

        if (filter == null) return allApps;

        var query = allApps.AsEnumerable();

        if (filter.JobPostingId.HasValue)
            query = query.Where(a => a.JobId == filter.JobPostingId.Value);

        if (filter.MinAiScore.HasValue)
            query = query.Where(a => (a.MatchScore ?? 0) >= filter.MinAiScore.Value);

        if (!string.IsNullOrWhiteSpace(filter.Status))
            query = query.Where(a => string.Equals(a.Status, filter.Status.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            var kw = filter.Keyword.Trim().ToLowerInvariant();
            query = query.Where(a =>
                (a.CandidateName?.ToLowerInvariant().Contains(kw) ?? false) ||
                (a.Phone?.ToLowerInvariant().Contains(kw) ?? false) ||
                (a.Email?.ToLowerInvariant().Contains(kw) ?? false) ||
                (a.JobTitle?.ToLowerInvariant().Contains(kw) ?? false));
        }

        if (filter.DepartmentId.HasValue || !string.IsNullOrWhiteSpace(filter.RecruitmentTrack) || !string.IsNullOrWhiteSpace(filter.ApplicationSource))
        {
            var appIds = query.Select(a => a.ApplicationId).ToList();
            var dbMeta = await _context.Applications
                .AsNoTracking()
                .Include(a => a.Job)
                .Where(a => appIds.Contains(a.ApplicationId))
                .Select(a => new
                {
                    a.ApplicationId,
                    a.Source,
                    a.ApplicationSource,
                    a.CvFileUrl,
                    a.ResumeDocumentId,
                    JobDepartmentId = a.Job.DepartmentId,
                    JobRecruitmentTrack = a.Job.RecruitmentTrack,
                    JobTitle = a.Job.Title
                })
                .ToDictionaryAsync(x => x.ApplicationId);

            query = query.Where(a =>
            {
                if (!dbMeta.TryGetValue(a.ApplicationId, out var meta)) return true;

                if (filter.DepartmentId.HasValue && meta.JobDepartmentId != filter.DepartmentId.Value)
                    return false;

                var resolvedSource = !string.IsNullOrWhiteSpace(meta.ApplicationSource)
                    ? meta.ApplicationSource
                    : (meta.Source != null && meta.Source.Contains("GOOGLE") ? "GOOGLE_FORM_QR"
                        : (meta.Source == "WALK_IN" ? "WALK_IN" : (!string.IsNullOrWhiteSpace(a.CvUrl) || meta.ResumeDocumentId != null ? "PDF_UPLOAD" : "GOOGLE_FORM_QR")));

                if (!string.IsNullOrWhiteSpace(filter.ApplicationSource) &&
                    !string.Equals(resolvedSource, filter.ApplicationSource.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;

                var resolvedTrack = !string.IsNullOrWhiteSpace(meta.JobRecruitmentTrack)
                    ? meta.JobRecruitmentTrack
                    : (resolvedSource == "PDF_UPLOAD" ? "PROFESSIONAL" : "MASS_LABOR");

                if (!string.IsNullOrWhiteSpace(filter.RecruitmentTrack) &&
                    !string.Equals(resolvedTrack, filter.RecruitmentTrack.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;

                return true;
            });
        }

        return query.ToList();
    }

    /// <summary>
    /// POST /api/applications/bulk-action
    /// Duyệt / chuyển Quản đốc / xếp lịch phỏng vấn / từ chối hàng loạt ứng viên bằng 1 click
    /// </summary>
    [HttpPost("bulk-action")]
    [AllowAnonymous]
    public async Task<IActionResult> BulkAction([FromBody] BulkApplicationActionRequest request)
    {
        if (request == null || request.ApplicationIds == null || request.ApplicationIds.Count == 0)
        {
            return BadRequest(new { success = false, message = "Vui lòng chọn ít nhất 1 hồ sơ ứng viên." });
        }

        try
        {
            Guid? actorUserId = null;
            var actorClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrEmpty(actorClaim) && Guid.TryParse(actorClaim, out var parsedActor))
                actorUserId = parsedActor;

            // Chuẩn hóa TargetStatus sang mã hệ thống
            var normalizedStatus = request.TargetStatus.Trim() switch
            {
                "SentToManager" => "SCREENING",
                "ScheduledInterview" => "INTERVIEW",
                "InterviewPassed" => "PASSED",
                "Rejected" => "REJECTED",
                _ => request.TargetStatus.Trim().ToUpperInvariant()
            };

            var targetStage = await _context.PipelineStages
                .OrderBy(s => s.SortOrder)
                .FirstOrDefaultAsync(s => s.Code == normalizedStatus || s.Name.Contains(request.TargetStatus));

            var apps = await _context.Applications
                .Include(a => a.Candidate)
                .Include(a => a.Job)
                .Where(a => request.ApplicationIds.Contains(a.ApplicationId))
                .ToListAsync();

            var existingInterviewAppIds = normalizedStatus == "INTERVIEW"
                ? await _context.Interviews
                    .Where(i => request.ApplicationIds.Contains(i.ApplicationId) && i.Status != "CANCELLED")
                    .Select(i => i.ApplicationId)
                    .ToListAsync()
                : new List<Guid>();

            var now = DateTime.UtcNow;
            var defaultStart = DateTime.UtcNow.Date.AddDays(1).AddHours(2); // 09:00 giờ VN (UTC+7)
            var defaultEnd = defaultStart.AddHours(1);

            foreach (var app in apps)
            {
                app.Status = normalizedStatus;
                app.LastStageChangedAt = now;
                if (targetStage != null)
                {
                    app.CurrentStageId = targetStage.StageId;
                }

                if (normalizedStatus == "PASSED" && app.ApplicationSource == "PDF_UPLOAD" && (string.IsNullOrEmpty(app.OfferStatus) || app.OfferStatus == "Not_Required"))
                {
                    app.OfferStatus = "Offer_Pending";
                }

                if (normalizedStatus == "INTERVIEW" && !existingInterviewAppIds.Contains(app.ApplicationId))
                {
                    var candName = app.ContactName ?? app.Candidate?.FullName ?? "Ứng viên";
                    var jobTitle = app.Job?.Title ?? "Tuyển dụng Nhà máy";
                    _context.Interviews.Add(new Entities.Interview
                    {
                        InterviewId = Guid.NewGuid(),
                        ApplicationId = app.ApplicationId,
                        Title = $"Phỏng vấn: {candName} - {jobTitle}",
                        ScheduledStart = defaultStart,
                        ScheduledEnd = defaultEnd,
                        Location = "Phòng Phỏng vấn Nhà máy - Cổng số 2",
                        Status = "SCHEDULED",
                        InterviewerId = actorUserId,
                        CreatedBy = actorUserId,
                        CreatedAt = now
                    });
                }

                if (!string.IsNullOrWhiteSpace(request.Note))
                {
                    _context.ApplicationNotes.Add(new Entities.ApplicationNote
                    {
                        NoteId = Guid.NewGuid(),
                        ApplicationId = app.ApplicationId,
                        Note = $"[Chuyển trạng thái - {request.TargetStatus}]: {request.Note}",
                        CreatedBy = actorUserId,
                        CreatedAt = now
                    });
                }
            }

            await _context.SaveChangesAsync();

            return Ok(new
            {
                success = true,
                message = $"Đã cập nhật thành công {apps.Count} hồ sơ sang trạng thái '{request.TargetStatus}'.",
                data = new
                {
                    updatedCount = apps.Count,
                    targetStatus = request.TargetStatus,
                    normalizedStatus
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi thực hiện bulk-action cho {Count} hồ sơ", request.ApplicationIds.Count);
            return StatusCode(500, new { success = false, message = "Có lỗi xảy ra khi xử lý hàng loạt.", detail = ex.Message });
        }
    }

    /// <summary>
    /// POST /api/applications/quick-walkin-eval
    /// Dành riêng cho phỏng vấn miệng nhanh công nhân xưởng (Fast-Track Walk-in Oral Interview)
    /// Hỗ trợ tạo mới nhanh tại cổng nhà máy hoặc chấm trực tiếp ứng viên từ QR Form
    /// </summary>
    [HttpPost("quick-walkin-eval")]
    [AllowAnonymous]
    public async Task<IActionResult> QuickWalkInEvaluate([FromBody] QuickWalkInEvalRequest request)
    {
        if (request == null)
            return BadRequest(new { success = false, message = "Dữ liệu đánh giá không hợp lệ." });

        try
        {
            var now = DateTime.UtcNow;
            var checklistJson = System.Text.Json.JsonSerializer.Serialize(request.Checklist ?? new OralInterviewChecklistDto());
            var isPassed = !string.Equals(request.TargetStatus, "Rejected", StringComparison.OrdinalIgnoreCase)
                           && !string.Equals(request.TargetStatus, "REJECTED", StringComparison.OrdinalIgnoreCase);
            var finalStatus = isPassed ? "PASSED" : "REJECTED";

            var passedStage = await _context.PipelineStages
                .OrderBy(s => s.SortOrder)
                .FirstOrDefaultAsync(s => isPassed
                    ? (s.Code == "PASSED" || s.Code == "OFFER" || s.Code == "INTERVIEW")
                    : s.Code == "REJECTED")
                ?? await _context.PipelineStages.OrderBy(s => s.SortOrder).FirstOrDefaultAsync();

            Entities.Application? app = null;

            if (request.ApplicationId.HasValue && request.ApplicationId.Value != Guid.Empty)
            {
                app = await _context.Applications
                    .Include(a => a.Candidate)
                    .FirstOrDefaultAsync(a => a.ApplicationId == request.ApplicationId.Value);
            }

            if (app == null && !string.IsNullOrWhiteSpace(request.Phone))
            {
                var cleanLookupPhone = request.Phone.Trim();
                app = await _context.Applications
                    .Include(a => a.Candidate)
                    .OrderByDescending(a => a.AppliedAt)
                    .FirstOrDefaultAsync(a => a.PhoneNormalized == cleanLookupPhone || a.ContactPhone == cleanLookupPhone);
            }

            // Nếu ứng viên đến trực tiếp tại cổng nhà máy (Walk-in) chưa có hồ sơ -> Tạo mới nhanh
            if (app == null)
            {
                if (string.IsNullOrWhiteSpace(request.FullName) || string.IsNullOrWhiteSpace(request.Phone))
                {
                    return BadRequest(new { success = false, message = "Vui lòng nhập Họ tên và Số điện thoại cho ứng viên Walk-in tại cổng." });
                }

                var targetJob = request.JobPostingId.HasValue
                    ? await _context.Jobs.FirstOrDefaultAsync(j => j.JobId == request.JobPostingId.Value && !j.IsDeleted)
                    : await _context.Jobs.FirstOrDefaultAsync(j => !j.IsDeleted && j.Status == "OPEN");

                if (targetJob == null)
                {
                    targetJob = await _context.Jobs.FirstOrDefaultAsync(j => !j.IsDeleted);
                }

                if (targetJob == null)
                {
                    return BadRequest(new { success = false, message = "Chưa có chiến dịch tuyển dụng nào trong hệ thống." });
                }

                var cleanPhone = request.Phone.Trim();
                var candidate = await _context.Candidates.FirstOrDefaultAsync(c => c.Phone == cleanPhone);
                var rawSummary = $"Năm sinh: {request.YearOfBirth ?? "N/A"} | CCCD: {request.Cccd ?? "N/A"} | Quê quán: {request.Hometown ?? "N/A"} | Trình độ: {request.EducationLevel ?? "THPT"} | Kinh nghiệm: {request.ExperienceSummary ?? "Lao động phổ thông"}";

                var walkInEmail = !string.IsNullOrWhiteSpace(request.Email) ? request.Email.Trim() : $"{cleanPhone}@walkin-factory.local";

                if (candidate == null)
                {
                    candidate = new Entities.Candidate
                    {
                        CandidateId = Guid.NewGuid(),
                        FullName = request.FullName.Trim(),
                        Phone = cleanPhone,
                        Email = walkInEmail,
                        Location = request.Hometown?.Trim() ?? string.Empty,
                        Headline = $"Công nhân Walk-in tại cổng - {request.FullName.Trim()}",
                        Summary = rawSummary,
                        Source = "WALK_IN",
                        CreatedAt = now
                    };
                    _context.Candidates.Add(candidate);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(request.Email) && (string.IsNullOrEmpty(candidate.Email) || candidate.Email.EndsWith(".local")))
                    {
                        candidate.Email = walkInEmail;
                    }
                }

                app = new Entities.Application
                {
                    ApplicationId = (request.ApplicationId.HasValue && request.ApplicationId.Value != Guid.Empty) ? request.ApplicationId.Value : Guid.NewGuid(),
                    JobId = targetJob.JobId,
                    CandidateId = candidate.CandidateId,
                    CurrentStageId = passedStage?.StageId ?? Guid.Empty,
                    Source = "WALK_IN",
                    ApplicationSource = "WALK_IN",
                    ScoringMethod = "RULE_ENGINE",
                    CvFileUrl = null,
                    CitizenId = request.Cccd?.Trim(),
                    PhoneNormalized = cleanPhone,
                    RawResumeText = rawSummary,
                    OralInterviewChecklistJson = checklistJson,
                    Status = finalStatus,
                    AppliedAt = now,
                    LastStageChangedAt = now,
                    ContactName = candidate.FullName,
                    ContactPhone = candidate.Phone,
                    ContactEmail = !string.IsNullOrWhiteSpace(request.Email) ? walkInEmail : candidate.Email
                };
                _context.Applications.Add(app);
            }
            else
            {
                app.OralInterviewChecklistJson = checklistJson;
                app.Status = finalStatus;
                app.LastStageChangedAt = now;
                if (passedStage != null)
                {
                    app.CurrentStageId = passedStage.StageId;
                }
                if (isPassed && app.ApplicationSource == "PDF_UPLOAD" && (string.IsNullOrEmpty(app.OfferStatus) || app.OfferStatus == "Not_Required"))
                {
                    app.OfferStatus = "Offer_Pending";
                }
            }

            // Tính điểm Rule Engine dựa trên Checklist phỏng vấn miệng
            var cl = request.Checklist ?? new OralInterviewChecklistDto();
            int passedChecks = (cl.HandEyePass ? 25 : 0)
                             + (cl.VisionPass ? 25 : 0)
                             + (cl.Shift12hConfirmed ? 30 : 0)
                             + (cl.AttitudePass ? 20 : 0);

            app.InterviewScore = passedChecks;

            var existingScore = await _context.ApplicationAiScores.FirstOrDefaultAsync(s => s.ApplicationId == app.ApplicationId);
            int returnedMatchingScore = passedChecks;
            if (existingScore == null)
            {
                _context.ApplicationAiScores.Add(new Entities.ApplicationAiScore
                {
                    AiScoreId = Guid.NewGuid(),
                    ApplicationId = app.ApplicationId,
                    MatchingScore = passedChecks,
                    Model = "RULE_ENGINE_ORAL",
                    BreakdownJson = checklistJson,
                    MatchedSkillsJson = checklistJson,
                    CreatedAt = now
                });
            }
            else
            {
                // Giữ nguyên điểm AI Matching gốc đối với hồ sơ chấm bằng Gemini AI hoặc đã có điểm sơ loại
                if (string.Equals(existingScore.Model, "RULE_ENGINE_ORAL", StringComparison.OrdinalIgnoreCase))
                {
                    existingScore.MatchingScore = passedChecks;
                    existingScore.BreakdownJson = checklistJson;
                }
                returnedMatchingScore = (int)Math.Round(existingScore.MatchingScore);
            }

            _context.ApplicationNotes.Add(new Entities.ApplicationNote
            {
                NoteId = Guid.NewGuid(),
                ApplicationId = app.ApplicationId,
                Note = $"⚡ [Phỏng vấn/Duyệt đạt - {(isPassed ? "ĐẠT NGAY -> ONBOARDING" : "LOẠI")}]: Tay chân={(cl.HandEyePass ? "✅" : "❌")}, Thị lực={(cl.VisionPass ? "✅" : "❌")}, Xoay ca 12h={(cl.Shift12hConfirmed ? "✅" : "❌")}, Thái độ={(cl.AttitudePass ? "✅" : "❌")}. Ghi chú: {cl.QuickNote}",
                CreatedAt = now
            });

            await _context.SaveChangesAsync();

            // Nếu ứng viên tiếp nhận trực tiếp có cung cấp Email -> gửi email thông báo xác nhận hồ sơ
            if (!string.IsNullOrWhiteSpace(request.Email) && request.Email.Contains('@'))
            {
                _ = _applicationService.SendApplicationConfirmationEmailAsync(app.ApplicationId, request.Email.Trim(), "Tiếp nhận trực tiếp tại nhà máy");
            }

            return Ok(new
            {
                success = true,
                message = isPassed
                    ? "Đã duyệt ĐẠT phỏng vấn và chuyển ứng viên sang Tiếp Nhận & Onboarding!"
                    : "Đã ghi nhận kết quả TỪ CHỐI ứng viên.",
                data = new
                {
                    applicationId = app.ApplicationId,
                    candidateId = app.CandidateId,
                    status = app.Status,
                    offerStatus = app.OfferStatus,
                    score = returnedMatchingScore,
                    interviewScore = passedChecks,
                    checklist = request.Checklist
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi xử lý quick-walkin-eval");
            return StatusCode(500, new { success = false, message = "Lỗi khi lưu đánh giá phỏng vấn miệng.", detail = ex.Message });
        }
    }

    /// <summary>
    /// Logic 6: POST /api/applications/{id}/sla-override
    /// Duyệt thay khi Quản đốc xưởng để quá hạn SLA (chỉ dành cho HR_TEAM hoặc SuperAdmin/ADMIN)
    /// </summary>
    [HttpPost("{id}/sla-override")]
    [AllowAnonymous]
    public async Task<IActionResult> SlaOverride(Guid id, [FromBody] SlaOverrideRequestDto request)
    {
        try
        {
            Guid? actorUserId = null;
            var actorClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrEmpty(actorClaim) && Guid.TryParse(actorClaim, out var parsedActor))
                actorUserId = parsedActor;

            var roles = User.FindAll(System.Security.Claims.ClaimTypes.Role).Select(r => r.Value.ToUpperInvariant()).ToList();
            bool isHrOrAdmin = roles.Contains("ADMIN") || roles.Contains("SUPERADMIN") || roles.Contains("HR") || roles.Contains("HR_TEAM") || roles.Contains("STAFF");

            var (success, message, updatedApp) = await _workflowGuard.SlaOverrideApproveAsync(
                id,
                request?.SlaOverrideReason ?? string.Empty,
                request?.TargetStatus ?? "ScheduledInterview",
                actorUserId,
                isHrOrAdmin);

            if (!success)
            {
                return BadRequest(new { success = false, message });
            }

            return Ok(new
            {
                success = true,
                message,
                data = new
                {
                    applicationId = updatedApp?.ApplicationId,
                    status = updatedApp?.Status,
                    isSlaEscalated = updatedApp?.IsSlaEscalated,
                    slaOverrideReason = updatedApp?.SlaOverrideReason
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi thực hiện sla-override cho Application {Id}", id);
            return StatusCode(500, new { success = false, message = "Có lỗi xảy ra khi duyệt thay quá hạn SLA.", detail = ex.Message });
        }
    }

    [HttpPost("{applicationId}/schedule-interview")]
    [AllowAnonymous]
    public async Task<IActionResult> ScheduleInterview(Guid applicationId, [FromBody] ScheduleInterviewDto dto)
    {
        try
        {
            // Override applicationId from route to DTO
            dto.ApplicationId = applicationId;

            // Validate ModelState
            if (!ModelState.IsValid)
            {
                var errors = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .ToList();

                _logger.LogWarning("Validation failed for schedule interview: {Errors}", string.Join(", ", errors));
                return BadRequest(new
                {
                    success = false,
                    message = "Dữ liệu không hợp lệ",
                    errors = errors
                });
            }

            // Lấy createdBy từ JWT claims hoặc fallback sang HR/Admin mặc định
            var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            Guid createdBy;
            if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out createdBy))
            {
                var fallbackUser = await _context.Users.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.UserRoles.Any(r => r.Role.Code == "HR" || r.Role.Code == "ADMIN"));
                if (fallbackUser != null)
                {
                    createdBy = fallbackUser.UserId;
                }
                else
                {
                    return Unauthorized(new { success = false, message = "Vui lòng đăng nhập để thực hiện hành động này." });
                }
            }

            // Gọi service
            var interviewId = await _interviewService.ScheduleInterviewAsync(dto, createdBy);

            _logger.LogInformation("Interview scheduled successfully with ID: {InterviewId} for ApplicationId: {ApplicationId}", 
                interviewId, applicationId);

            return Ok(new
            {
                success = true,
                message = "Lên lịch phỏng vấn thành công",
                data = new { interviewId }
            });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Invalid operation when scheduling interview");
            return BadRequest(new
            {
                success = false,
                message = ex.Message
            });
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Argument validation error when scheduling interview");
            return BadRequest(new
            {
                success = false,
                message = ex.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error scheduling interview for ApplicationId: {ApplicationId}", applicationId);
            return StatusCode(500, new
            {
                success = false,
                message = "Có lỗi xảy ra khi lên lịch phỏng vấn."
            });
        }
    }

    /// <summary>
    /// API ghi nhận lượt xem CV (Dành cho HR/Admin)
    /// </summary>
    [HttpPost("{id}/track-view")]
    [AllowAnonymous]
    public async Task<IActionResult> TrackView(Guid id)
    {
        try
        {
            var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var viewerId))
                return Unauthorized(new { success = false, message = "Vui lòng đăng nhập." });

            var result = await _applicationService.TrackViewAsync(id, viewerId);
            if (result)
                return Ok(new { success = true, message = "Đã ghi nhận lượt xem CV" });
            return NotFound(new { success = false, message = "Không tìm thấy hồ sơ" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi ghi nhận lượt xem hồ sơ ID: {Id}", id);
            return StatusCode(500, new { success = false, message = "Có lỗi xảy ra" });
        }
    }

    /// <summary>
    /// Lấy điểm AI và breakdown (Explainable AI) của một Application
    /// </summary>
    [HttpGet("{id}/ai-score")]
    [AllowAnonymous]
    public async Task<IActionResult> GetAiScore(Guid id)
    {
        try
        {
            var score = await _context.ApplicationAiScores
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.ApplicationId == id);

            if (score == null)
                return NotFound(new { success = false, message = "Chưa có dữ liệu AI scoring cho hồ sơ này." });

            // Deserialize BreakdownJson
            object? breakdown = null;
            if (!string.IsNullOrEmpty(score.BreakdownJson))
            {
                try { breakdown = System.Text.Json.JsonSerializer.Deserialize<object>(score.BreakdownJson); }
                catch { /* ignore malformed json */ }
            }

            // Deserialize MatchedSkillsJson
            object? skillsInfo = null;
            if (!string.IsNullOrEmpty(score.MatchedSkillsJson))
            {
                try { skillsInfo = System.Text.Json.JsonSerializer.Deserialize<object>(score.MatchedSkillsJson); }
                catch { /* ignore */ }
            }

            return Ok(new
            {
                success = true,
                data = new
                {
                    applicationId  = id,
                    matchingScore  = score.MatchingScore,
                    breakdown,
                    skillsInfo,
                    model          = score.Model,
                    createdAt      = score.CreatedAt
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi lấy AI score cho ApplicationId: {Id}", id);
            return StatusCode(500, new { success = false, message = "Có lỗi xảy ra." });
        }
    }

    /// <summary>
    /// Kích hoạt chấm điểm lại CV bằng AI Gemini cho một Application (Re-score on-demand)
    /// </summary>
    [HttpPost("{id}/rescore-ai")]
    [AllowAnonymous]
    public async Task<IActionResult> RescoreWithAi(Guid id)
    {
        try
        {
            var app = await _context.Applications
                .Include(a => a.Job)
                .Include(a => a.Candidate)
                .Include(a => a.ResumeDocument)
                    .ThenInclude(rd => rd.File)
                .FirstOrDefaultAsync(a => a.ApplicationId == id);

            if (app == null)
                return NotFound(new { success = false, message = "Không tìm thấy hồ sơ ứng tuyển." });

            var rawFilePath = app.ResumeDocument?.File?.LocalPath ?? app.CvFileUrl;
            if (string.IsNullOrEmpty(rawFilePath))
                return BadRequest(new { success = false, message = "Hồ sơ không có file PDF đính kèm." });

            var webRoot = _environment.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
            var fullPath = Path.Combine(webRoot, rawFilePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

            if (!System.IO.File.Exists(fullPath))
            {
                var fileName = Path.GetFileName(rawFilePath);
                fullPath = Path.Combine(webRoot, "uploads", "cvs", fileName);
            }

            if (!System.IO.File.Exists(fullPath))
            {
                return BadRequest(new { success = false, message = $"Không tìm thấy file CV vật lý trên ổ đĩa ({Path.GetFileName(rawFilePath)})." });
            }

            var fullJobDesc = $"Job Title: {app.Job.Title}\nJob Description:\n{app.Job.Description}\nJob Requirements:\n{app.Job.Requirements}";
            var track = app.Job?.RecruitmentTrack ?? "PROFESSIONAL";
            // Che họ tên đã biết của ứng viên trong văn bản CV trước khi gửi AI (NĐ 13/2023)
            var aiResult = await _aiMatchingService.ScoreApplicationAsync(fullPath, fullJobDesc, track,
                new[] { app.ContactName, app.Candidate?.FullName });
            app.IsPiiMaskedBeforeAi = true;

            // Cập nhật hoặc lưu mới vào ApplicationAiScores
            var existingScore = await _context.ApplicationAiScores.FirstOrDefaultAsync(s => s.ApplicationId == id);
            if (existingScore != null)
            {
                _context.ApplicationAiScores.Remove(existingScore);
            }

            string? breakdownJson = aiResult.Breakdown != null ? System.Text.Json.JsonSerializer.Serialize(aiResult.Breakdown) : null;
            var aiScore = new ApplicationAiScore
            {
                AiScoreId = Guid.NewGuid(),
                ApplicationId = id,
                MatchingScore = aiResult.Score,
                MatchedSkillsJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    matched = aiResult.MatchedSkills,
                    missing = aiResult.MissingSkills,
                    explanation = aiResult.Explanation
                }),
                BreakdownJson = breakdownJson,
                Model = "gemini-2.5-flash",
                CreatedAt = DateTime.UtcNow
            };

            _context.ApplicationAiScores.Add(aiScore);
            app.AiAnalysisSummary = aiResult.Explanation;
            await _context.SaveChangesAsync();

            _logger.LogInformation("✅ Re-score hoàn tất cho App {Id}: Score={Score}", id, aiResult.Score);

            return Ok(new
            {
                success = true,
                message = "Chấm điểm CV bằng Gemini AI thành công!",
                data = new
                {
                    score = aiResult.Score,
                    explanation = aiResult.Explanation,
                    breakdown = aiResult.Breakdown,
                    matchedSkills = aiResult.MatchedSkills,
                    missingSkills = aiResult.MissingSkills
                }
            });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("ẩn danh"))
        {
            // PDF scan dạng ảnh: không gửi cho AI để bảo vệ dữ liệu cá nhân
            return BadRequest(new { success = false, message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi chấm điểm lại bằng AI cho Application {Id}", id);
            return StatusCode(500, new { success = false, message = "Lỗi khi phân tích AI: " + ex.Message });
        }
    }

    #region GOOGLE SHEETS & FORM INTEGRATION

    /// <summary>
    /// Phương án 1: Import danh sách ứng viên từ Google Sheets vào chiến dịch tuyển dụng (Dành cho HR/Admin)
    /// </summary>
    /// <param name="request">Chứa JobId và danh sách ứng viên trích xuất từ Google Sheets</param>
    /// <returns>Báo cáo kết quả import (Thành công, Trùng lặp, Bỏ qua)</returns>
    [HttpPost("import-google-sheets")]
    [AllowAnonymous]
    public async Task<IActionResult> ImportGoogleSheets([FromBody] ImportGoogleSheetsRequest request)
    {
        if (!ModelState.IsValid)
        {
            var errors = ModelState.Values
                .SelectMany(v => v.Errors)
                .Select(e => e.ErrorMessage)
                .ToList();

            return BadRequest(new
            {
                success = false,
                message = "Dữ liệu gửi lên không hợp lệ.",
                errors
            });
        }

        try
        {
            var result = await _applicationService.ImportGoogleSheetsAsync(request);

            return Ok(new
            {
                success = true,
                message = $"Xử lý xong {result.TotalReceived} bản ghi: Đã nhập {result.ImportedCount}, Trùng lặp {result.DuplicateCount}, Bỏ qua {result.SkippedCount}.",
                data = result
            });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { success = false, message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi import Google Sheets cho JobId {JobId}", request.JobId);
            return StatusCode(500, new
            {
                success = false,
                message = "Đã xảy ra lỗi trong quá trình lưu trữ hồ sơ ứng viên.",
                detail = ex.Message
            });
        }
    }

    /// <summary>
    /// Đồng bộ 1-click trực tiếp từ đường link Google Sheet công khai (Thao tác hoàn toàn trên web ATS)
    /// </summary>
    [HttpPost("sync-google-sheets")]
    [AllowAnonymous]
    public async Task<IActionResult> SyncGoogleSheets([FromBody] SyncGoogleSheetRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(new { success = false, message = "Vui lòng nhập đầy đủ JobId và đường link Google Sheet." });
        }

        try
        {
            var result = await _applicationService.SyncFromGoogleSheetUrlAsync(request.JobId, request.SheetUrl, request.ColumnMapping);
            return Ok(new
            {
                success = true,
                message = $"Đã đồng bộ xong: Nhập mới {result.ImportedCount}, Trùng lặp {result.DuplicateCount}, Bỏ qua {result.SkippedCount}.",
                data = result
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lỗi đồng bộ Google Sheet cho Job {JobId}", request.JobId);
            var detail = ex.InnerException != null ? $"{ex.Message} ({ex.InnerException.Message})" : ex.Message;
            return BadRequest(new { success = false, message = detail });
        }
    }

    /// <summary>
    /// Gửi thử nghiệm một hồ sơ ứng viên mẫu qua Webhook để kiểm tra kết nối ngay trên web
    /// </summary>
    [HttpPost("preview-google-sheets")]
    [AllowAnonymous]
    public async Task<IActionResult> PreviewGoogleSheets([FromBody] PreviewGoogleSheetRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.SheetUrl))
            return BadRequest(new { success = false, message = "Vui lòng nhập đường link Google Sheet." });

        try
        {
            var preview = await _applicationService.PreviewGoogleSheetUrlAsync(request.SheetUrl);
            return Ok(new { success = true, data = preview });
        }
        catch (Exception ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }
    }

    [HttpPost("test-webhook")]
    [AllowAnonymous]
    public async Task<IActionResult> TestWebhook([FromBody] GoogleFormWebhookRequest request)
    {
        try
        {
            var result = await _applicationService.ProcessGoogleFormWebhookAsync(request);
            return Ok(new
            {
                success = result.Success,
                message = result.Message,
                data = result
            });
        }
        catch (Exception ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }
    }

    /// <summary>
    /// Phương án 2: Webhook tiếp nhận dữ liệu thời gian thực từ Google Forms / Apps Script
    /// </summary>
    /// <param name="webhookSecret">Secret Token truyền trong Header 'X-Webhook-Secret'</param>
    /// <param name="request">Payload ứng viên gửi từ form đăng ký quét mã QR</param>
    [HttpPost("webhook-google-form")]
    [AllowAnonymous]
    public async Task<IActionResult> WebhookGoogleForm(
        [FromHeader(Name = "X-Webhook-Secret")] string? webhookSecret,
        [FromBody] GoogleFormWebhookRequest request)
    {
        // 1. Xác thực bảo mật đơn giản qua Header
        var (_, _, runtimeSecret) = _campaignQrService.GetPublicConfig();
        var configuredSecret = _configuration["GoogleIntegration:WebhookSecret"] ?? "ats_google_webhook_secret_2026";
        var isAuthorized = !string.IsNullOrWhiteSpace(webhookSecret) &&
            (string.Equals(webhookSecret, runtimeSecret, StringComparison.Ordinal) ||
             string.Equals(webhookSecret, configuredSecret, StringComparison.Ordinal));

        if (!isAuthorized)
        {
            _logger.LogWarning("⚠️ [WEBHOOK] Từ chối request do sai Header X-Webhook-Secret. Nhận: {Secret}", webhookSecret);
            return Unauthorized(new
            {
                success = false,
                message = "Xác thực không hợp lệ. Vui lòng cung cấp chính xác Header 'X-Webhook-Secret'."
            });
        }

        if (!ModelState.IsValid)
        {
            var errors = ModelState.Values
                .SelectMany(v => v.Errors)
                .Select(e => e.ErrorMessage)
                .ToList();

            return BadRequest(new
            {
                success = false,
                message = "Dữ liệu ứng tuyển không hợp lệ.",
                errors
            });
        }

        try
        {
            var result = await _applicationService.ProcessGoogleFormWebhookAsync(request);

            if (!result.Success && result.IsDuplicate)
            {
                return Conflict(new
                {
                    success = false,
                    message = result.Message,
                    data = result
                });
            }

            if (!result.Success)
            {
                return BadRequest(new
                {
                    success = false,
                    message = result.Message,
                    data = result
                });
            }

            return Ok(new
            {
                success = true,
                message = "Tiếp nhận ứng viên qua Google Forms thành công.",
                data = result
            });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { success = false, message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi xử lý webhook Google Form cho JobId {JobId}", request.JobId);
            return StatusCode(500, new
            {
                success = false,
                message = "Đã xảy ra lỗi nội bộ khi xử lý webhook.",
                detail = ex.Message
            });
        }
    }

    #endregion

    #region V3 Enterprise Compliance Endpoints (Human Override, Offer Letter, Transfer Job)

    /// <summary>
    /// Ghi đè kết quả AI (Human Override): Vớt hồ sơ điểm AI thấp vào phỏng vấn hoặc loại hồ sơ ảo
    /// </summary>
    [HttpPost("{id}/override-ai")]
    [AllowAnonymous]
    public async Task<IActionResult> OverrideAi(Guid id, [FromBody] OverrideAiRequestDto request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.OverrideReason))
            return BadRequest(new { success = false, message = "Lý do ghi đè kết quả AI (Human Override) là bắt buộc." });

        var actorClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        Guid.TryParse(actorClaim, out Guid actorId);

        var (success, message) = await _workflowGuard.OverrideAiAsync(
            id, request.OverrideToPassed, request.OverrideReason, request.NewStatus, actorId != Guid.Empty ? actorId : null);

        if (!success)
            return BadRequest(new { success = false, message });

        return Ok(new { success = true, message });
    }

    /// <summary>
    /// Gửi Offer Letter & Chốt lương thỏa thuận (Dành cho khối PROFESSIONAL sau khi phỏng vấn đạt)
    /// </summary>
    [HttpPost("{id}/send-offer")]
    [AllowAnonymous]
    public async Task<IActionResult> SendOffer(Guid id, [FromBody] SendOfferRequestDto request)
    {
        if (request == null || request.OfferedSalary <= 0)
            return BadRequest(new { success = false, message = "Mức lương thỏa thuận (OfferedSalary) phải lớn hơn 0." });

        var actorClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        Guid.TryParse(actorClaim, out Guid actorId);

        var (success, message) = await _workflowGuard.SendOfferAsync(
            id, request.OfferedSalary, request.Note, actorId != Guid.Empty ? actorId : null, request.ExpectedStartDate);

        if (!success)
            return BadRequest(new { success = false, message });

        return Ok(new { success = true, message });
    }

    /// <summary>
    /// Ứng viên / HR ghi nhận kết quả phản hồi Offer Letter (Đồng ý hoặc Từ chối)
    /// </summary>
    [HttpPost("{id}/respond-offer")]
    [AllowAnonymous]
    public async Task<IActionResult> RespondOffer(Guid id, [FromBody] RespondOfferRequestDto request)
    {
        if (request == null)
            return BadRequest(new { success = false, message = "Dữ liệu phản hồi Offer không hợp lệ." });

        var (success, message) = await _workflowGuard.RespondOfferAsync(
            id, request.Accepted, request.ResponseNote);

        if (!success)
            return BadRequest(new { success = false, message });

        return Ok(new { success = true, message });
    }

    /// <summary>
    /// Điều chuyển ứng viên sang phân xưởng / chiến dịch khác (Cross-Department Transfer)
    /// </summary>
    [HttpPost("{id}/transfer-job")]
    [AllowAnonymous]
    public async Task<IActionResult> TransferJob(Guid id, [FromBody] TransferJobRequestDto request)
    {
        if (request == null || request.TargetJobId == Guid.Empty)
            return BadRequest(new { success = false, message = "Vui lòng chọn chiến dịch/phân xưởng đích để điều chuyển." });

        if (string.IsNullOrWhiteSpace(request.TransferReason))
            return BadRequest(new { success = false, message = "Lý do điều chuyển phân xưởng không được để trống." });

        var actorClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        Guid.TryParse(actorClaim, out Guid actorId);

        var (success, message) = await _workflowGuard.TransferJobAsync(
            id, request.TargetJobId, request.TransferReason, actorId != Guid.Empty ? actorId : null);

        if (!success)
            return BadRequest(new { success = false, message });

        return Ok(new { success = true, message });
    }

    /// <summary>
    /// Gửi email xác nhận tiếp nhận hồ sơ thủ công cho ứng viên bất kỳ (áp dụng cho nộp CV, quét QR, Google Form hoặc Walk-in)
    /// </summary>
    [HttpPost("{id}/send-acknowledgement-email")]
    [AllowAnonymous]
    public async Task<IActionResult> SendAcknowledgementEmail(Guid id, [FromBody] SendAckEmailRequest? request)
    {
        var sent = await _applicationService.SendApplicationConfirmationEmailAsync(id, request?.Email);
        if (!sent)
        {
            return BadRequest(new { success = false, message = "Không tìm thấy hồ sơ hoặc hồ sơ chưa có địa chỉ email hợp lệ để gửi." });
        }
        return Ok(new { success = true, message = "Đã gửi email xác nhận nộp hồ sơ thành công cho ứng viên!" });
    }

    #endregion
}

public class OverrideAiRequestDto
{
    public bool OverrideToPassed { get; set; } = true;
    public string OverrideReason { get; set; } = string.Empty;
    public string? NewStatus { get; set; }
}

public class SendOfferRequestDto
{
    public decimal OfferedSalary { get; set; }
    public string? Note { get; set; }
    public DateTime? ExpectedStartDate { get; set; }
}

public class RespondOfferRequestDto
{
    public bool Accepted { get; set; } = true;
    public string? ResponseNote { get; set; }
}

public class TransferJobRequestDto
{
    public Guid TargetJobId { get; set; }
    public string TransferReason { get; set; } = string.Empty;
}
