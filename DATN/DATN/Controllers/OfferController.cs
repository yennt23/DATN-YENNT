using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using DATN.Services.Interfaces;
using System.Text;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using DATN.Data;
using DATN.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace DATN.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class OfferController : ControllerBase
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly DATNContext _context;
        private readonly ILogger<OfferController> _logger;
        private const string OfferSnapshotPrefix = "[OFFER_SNAPSHOT]";

        public OfferController(
            IServiceScopeFactory scopeFactory,
            DATNContext context,
            ILogger<OfferController> logger)
        {
            _scopeFactory = scopeFactory;
            _context = context;
            _logger = logger;
        }

        /// <summary>
        /// Send Offer Letter Email
        /// </summary>
        [HttpPost("send-offer-letter")]
        public IActionResult SendOfferLetter([FromBody] SendOfferLetterDto dto)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dto.CandidateEmail) || string.IsNullOrWhiteSpace(dto.CandidateName))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Thiếu thông tin người nhận Offer"
                    });
                }

                var requestId = Guid.NewGuid().ToString("N");
                var requestedBy = GetUserId();

                _logger.LogInformation(
                    "Queued offer email request {RequestId} for {Email}",
                    requestId,
                    dto.CandidateEmail
                );

                QueueOfferLetterEmail(dto, requestId, requestedBy);

                return Accepted(new
                {
                    success = true,
                    message = "Yêu cầu gửi Offer đã được tiếp nhận. Hệ thống đang xử lý gửi email.",
                    status = "queued",
                    requestId,
                    sentTo = dto.CandidateEmail,
                    queuedAt = DateTime.UtcNow
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, " Error sending offer letter to {Email}", dto.CandidateEmail);
                return StatusCode(500, new
                {
                    success = false,
                    message = "Có lỗi xảy ra khi gửi email Offer"
                });
            }
        }

        private void QueueOfferLetterEmail(SendOfferLetterDto dto, string requestId, Guid requestedBy)
        {
            // Clone payload để tránh race condition nếu object bị mutate sau khi request kết thúc.
            var payload = new SendOfferLetterDto
            {
                ApplicationId = dto.ApplicationId,
                CandidateName = dto.CandidateName,
                CandidateEmail = dto.CandidateEmail,
                Position = dto.Position,
                Salary = dto.Salary,
                StartDate = dto.StartDate,
                ExpiryDate = dto.ExpiryDate,
                ContractType = dto.ContractType,
                CcInterviewer = dto.CcInterviewer,
                AdditionalCcEmails = dto.AdditionalCcEmails
            };

            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();
                    var interviewService = scope.ServiceProvider.GetRequiredService<IInterviewService>();
                    var applicationService = scope.ServiceProvider.GetRequiredService<IApplicationService>();
                    var dbContext = scope.ServiceProvider.GetRequiredService<DATNContext>();

                    var emailBody = GenerateOfferEmailHtml(payload);
                    var ccEmails = new List<string>();

                    if (payload.CcInterviewer &&
                        !string.IsNullOrWhiteSpace(payload.ApplicationId) &&
                        Guid.TryParse(payload.ApplicationId, out var appIdForInterviewer))
                    {
                        try
                        {
                            var interview = await interviewService.GetInterviewByApplicationIdAsync(appIdForInterviewer);
                            if (interview != null && !string.IsNullOrWhiteSpace(interview.InterviewerEmail))
                            {
                                ccEmails.Add(interview.InterviewerEmail);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "[{RequestId}] Failed to resolve interviewer email for CC", requestId);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(payload.AdditionalCcEmails))
                    {
                        var additionalEmails = payload.AdditionalCcEmails
                            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(email => email.Trim())
                            .Where(email => !string.IsNullOrWhiteSpace(email));
                        ccEmails.AddRange(additionalEmails);
                    }

                    if (ccEmails.Count > 0)
                    {
                        await emailService.SendEmailWithCcAsync(
                            toEmail: payload.CandidateEmail,
                            ccEmails: ccEmails,
                            subject: $"[ATS Industrial] Thư Mời Nhận Việc (Job Offer) - {payload.Position}",
                            body: emailBody
                        );
                    }
                    else
                    {
                        await emailService.SendEmailAsync(
                            toEmail: payload.CandidateEmail,
                            subject: $"[ATS Industrial] Thư Mời Nhận Việc (Job Offer) - {payload.Position}",
                            body: emailBody
                        );
                    }

                    if (!string.IsNullOrWhiteSpace(payload.ApplicationId) && Guid.TryParse(payload.ApplicationId, out var applicationId))
                    {
                        await applicationService.UpdateStatusAsync(applicationId, "Offer_Sent");
                        await SaveOfferSnapshotAsync(dbContext, applicationId, payload, requestedBy);
                    }

                    _logger.LogInformation("[{RequestId}] Offer email processed successfully for {Email}", requestId, payload.CandidateEmail);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[{RequestId}] Error while processing queued offer email for {Email}", requestId, dto.CandidateEmail);
                }
            });
        }

        /// <summary>
        /// Candidate xem lại chi tiết Offer đã gửi cho hồ sơ của chính mình
        /// </summary>
        [HttpGet("application/{applicationId:guid}/detail")]
        public async Task<IActionResult> GetOfferDetail(Guid applicationId)
        {
            try
            {
                var userId = GetUserId();
                if (userId == Guid.Empty)
                {
                    return Unauthorized();
                }

                var app = await _context.Applications
                    .AsNoTracking()
                    .Include(a => a.Candidate)
                    .Include(a => a.Job)
                    .FirstOrDefaultAsync(a => a.ApplicationId == applicationId);

                if (app == null)
                {
                    return NotFound(new { success = false, message = "Không tìm thấy hồ sơ ứng tuyển." });
                }

                // Chỉ candidate sở hữu hồ sơ hoặc HR/Admin mới được xem.
                var role = User.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty;
                var isPrivileged = role == "HR" || role == "ADMIN";
                if (!isPrivileged)
                {
                    var candidateUserId = await _context.Candidates
                        .AsNoTracking()
                        .Where(c => c.CandidateId == app.CandidateId)
                        .Select(c => c.UserId)
                        .FirstOrDefaultAsync();

                    if (!candidateUserId.HasValue || candidateUserId.Value != userId)
                    {
                        return Forbid();
                    }
                }

                var note = await _context.ApplicationNotes
                    .AsNoTracking()
                    .Where(n => n.ApplicationId == applicationId && n.Note.StartsWith(OfferSnapshotPrefix))
                    .OrderByDescending(n => n.CreatedAt)
                    .FirstOrDefaultAsync();

                var utcSentDateTime = DateTime.SpecifyKind(
                    note?.CreatedAt ?? (app.LastStageChangedAt != default ? app.LastStageChangedAt : app.AppliedAt),
                    DateTimeKind.Utc
                );

                if (note != null)
                {
                    var json = note.Note.Substring(OfferSnapshotPrefix.Length);
                    var snapshot = JsonSerializer.Deserialize<OfferSnapshotDto>(json);
                    if (snapshot != null)
                    {
                        return Ok(new
                        {
                            success = true,
                            data = new
                            {
                                applicationId,
                                candidateName = app.ContactName ?? app.Candidate?.FullName ?? snapshot.CandidateName,
                                position = !string.IsNullOrWhiteSpace(snapshot.Position) ? snapshot.Position : (app.Job?.Title ?? "Vị trí tuyển dụng"),
                                salary = snapshot.Salary > 0 ? snapshot.Salary : (app.OfferedSalary ?? 0),
                                startDate = snapshot.StartDate,
                                expiryDate = snapshot.ExpiryDate,
                                contractType = snapshot.ContractType,
                                note = app.OfferResponseNote ?? string.Empty,
                                offerSentAt = utcSentDateTime.ToString("o")
                            }
                        });
                    }
                }

                // Fallback: Lấy trực tiếp từ dữ liệu Offer đã lưu trên bảng Applications (SendOfferAsync)
                if (app.OfferedSalary.HasValue || !string.IsNullOrWhiteSpace(app.OfferStatus) && app.OfferStatus != "Not_Required")
                {
                    var sentDate = app.LastStageChangedAt != default ? app.LastStageChangedAt : app.AppliedAt;
                    var startDate = sentDate.AddDays(7).ToString("yyyy-MM-dd");
                    var expiryDate = (app.OfferExpiresAt ?? sentDate.AddDays(3)).ToString("yyyy-MM-dd");
                    var contractType = (app.Job?.RecruitmentTrack == "MASS_LABOR") ? "OFFICIAL_1Y" : "PROBATION";

                    return Ok(new
                    {
                        success = true,
                        data = new
                        {
                            applicationId,
                            candidateName = app.ContactName ?? app.Candidate?.FullName ?? "Ứng viên",
                            position = app.Job?.Title ?? "Vị trí tuyển dụng",
                            salary = app.OfferedSalary ?? 0,
                            startDate,
                            expiryDate,
                            contractType,
                            note = app.OfferResponseNote ?? "Theo quy định chế độ đãi ngộ và phụ cấp của công ty.",
                            offerSentAt = utcSentDateTime.ToString("o")
                        }
                    });
                }

                return NotFound(new { success = false, message = "Chưa có chi tiết Offer cho hồ sơ này." });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, " Error getting offer detail for application {ApplicationId}", applicationId);
                return StatusCode(500, new { success = false, message = "Lỗi tải chi tiết Offer." });
            }
        }

        private static async Task SaveOfferSnapshotAsync(DATNContext context, Guid applicationId, SendOfferLetterDto dto, Guid createdBy)
        {
            var snapshot = new OfferSnapshotDto
            {
                CandidateName = dto.CandidateName,
                CandidateEmail = dto.CandidateEmail,
                Position = dto.Position,
                Salary = dto.Salary,
                StartDate = dto.StartDate,
                ExpiryDate = dto.ExpiryDate,
                ContractType = dto.ContractType,
                CcInterviewer = dto.CcInterviewer,
                AdditionalCcEmails = dto.AdditionalCcEmails
            };

            var note = new ApplicationNote
            {
                ApplicationId = applicationId,
                Note = OfferSnapshotPrefix + JsonSerializer.Serialize(snapshot),
                CreatedBy = createdBy == Guid.Empty ? null : createdBy,
                CreatedAt = DateTime.UtcNow
            };

            context.ApplicationNotes.Add(note);
            await context.SaveChangesAsync();
        }

        private Guid GetUserId()
        {
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)
                ?? User.FindFirst(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Sub);

            if (userIdClaim != null && Guid.TryParse(userIdClaim.Value, out var userId))
            {
                return userId;
            }

            return Guid.Empty;
        }

        /// <summary>
        /// Generate Offer Email HTML Template
        /// </summary>
        private string GenerateOfferEmailHtml(SendOfferLetterDto dto)
        {
            var contractTypeName = dto.ContractType switch
            {
                "PROBATION" => "Thử việc 2 tháng",
                "OFFICIAL_1Y" => "Chính thức 1 năm",
                "OFFICIAL_3Y" => "Chính thức 3 năm",
                "FREELANCE" => "Cộng tác viên (Freelance)",
                _ => dto.ContractType
            };

            var startDateFormatted = DateTime.TryParse(dto.StartDate, out var parsedStart)
                ? parsedStart.ToString("dd/MM/yyyy")
                : dto.StartDate;
            var expiryDateFormatted = DateTime.TryParse(dto.ExpiryDate, out var parsedExpiry)
                ? parsedExpiry.ToString("dd/MM/yyyy")
                : dto.ExpiryDate;
            var salaryFormatted = dto.Salary.ToString("N0");
            var safeCandidateName = System.Net.WebUtility.HtmlEncode(dto.CandidateName);
            var safePosition = System.Net.WebUtility.HtmlEncode(dto.Position);
            var safeContract = System.Net.WebUtility.HtmlEncode(contractTypeName);

            return $@"<!DOCTYPE html>
<html lang=""vi"">
<head>
<meta charset=""UTF-8"" />
<style>
  body {{ font-family: 'Segoe UI', Arial, sans-serif; background-color: #f4f6f9; margin: 0; padding: 24px; color: #1e293b; }}
  .wrapper {{ max-width: 600px; margin: 0 auto; background: #ffffff; border-radius: 12px; overflow: hidden; box-shadow: 0 4px 16px rgba(15,23,42,0.08); }}
  .header {{ background: linear-gradient(135deg, #2563eb 0%, #1d4ed8 100%); color: #ffffff; padding: 28px 32px; }}
  .header .brand {{ font-size: 13px; letter-spacing: 1px; text-transform: uppercase; opacity: 0.9; margin-bottom: 6px; }}
  .header h1 {{ margin: 0; font-size: 22px; font-weight: 700; }}
  .content {{ padding: 28px 32px; line-height: 1.65; font-size: 14px; }}
  .card {{ background: #f8fafc; border: 1px solid #e2e8f0; border-left: 4px solid #2563eb; border-radius: 8px; padding: 16px 20px; margin: 20px 0; }}
  .card table {{ width: 100%; border-collapse: collapse; font-size: 13.5px; }}
  .card td {{ padding: 6px 0; vertical-align: top; }}
  .card td.label {{ color: #64748b; width: 42%; }}
  .card td.value {{ color: #0f172a; font-weight: 600; }}
  .steps {{ background: #f0fdf4; border: 1px solid #bbf7d0; border-radius: 8px; padding: 14px 18px; margin: 18px 0; font-size: 13.5px; color: #166534; }}
  .footer {{ background: #f8fafc; border-top: 1px solid #e2e8f0; padding: 18px 32px; font-size: 12px; color: #64748b; text-align: center; }}
</style>
</head>
<body>
  <div class=""wrapper"">
    <div class=""header"">
      <div class=""brand"">HỆ THỐNG TUYỂN DỤNG ATS INDUSTRIAL</div>
      <h1>Thư Mời Nhận Việc (Job Offer)</h1>
    </div>
    <div class=""content"">
      <p>Kính gửi <strong>{safeCandidateName}</strong>,</p>
      <p>Chúc mừng bạn đã xuất sắc vượt qua vòng phỏng vấn cho vị trí <strong>{safePosition}</strong>. Bộ phận Tuyển dụng trân trọng gửi tới bạn Thư mời nhận việc với các điều khoản chính thức sau:</p>

      <div class=""card"">
        <table>
          <tr><td class=""label"">Vị trí tiếp nhận:</td><td class=""value"">{safePosition}</td></tr>
          <tr><td class=""label"">Mức lương thỏa thuận:</td><td class=""value"" style=""color:#1d4ed8; font-size:15px;"">{salaryFormatted} VNĐ / tháng</td></tr>
          <tr><td class=""label"">Ngày dự kiến nhận việc:</td><td class=""value"">{startDateFormatted}</td></tr>
          <tr><td class=""label"">Loại hợp đồng:</td><td class=""value"">{safeContract}</td></tr>
          <tr><td class=""label"">Hạn phản hồi Offer:</td><td class=""value"" style=""color:#dc2626;"">{expiryDateFormatted}</td></tr>
        </table>
      </div>

      <div class=""steps"">
        <strong>Hướng dẫn xác nhận Offer:</strong><br/>
        • Vui lòng đăng nhập Cổng Ứng Viên (mục <strong>Hồ sơ của tôi</strong>) để xem chi tiết và bấm <strong>Đồng ý / Từ chối Offer</strong> trước ngày <strong>{expiryDateFormatted}</strong>.<br/>
        • Sau khi xác nhận, Bộ phận Nhân sự sẽ liên hệ hướng dẫn thủ tục tiếp nhận (Onboarding) và bổ sung hồ sơ.
      </div>

      <p>Rất mong được chào đón bạn gia nhập đội ngũ của chúng tôi!</p>
      <p style=""margin-bottom:0;"">Trân trọng,<br/><strong>Ban Nhân Sự &amp; Tuyển Dụng ATS Industrial</strong></p>
    </div>
    <div class=""footer"">
      Email này được gửi tự động từ Hệ thống Quản lý Tuyển dụng ATS Industrial. Vui lòng không trả lời trực tiếp email này.
    </div>
  </div>
</body>
</html>";
        }
    }

    // DTO
    public class SendOfferLetterDto
    {
        public string ApplicationId { get; set; } = string.Empty; // Renamed from CandidateId - this is the Application ID
        public string CandidateName { get; set; } = string.Empty;
        public string CandidateEmail { get; set; } = string.Empty;
        public string Position { get; set; } = string.Empty;
        public decimal Salary { get; set; }
        public string StartDate { get; set; } = string.Empty;
        public string ExpiryDate { get; set; } = string.Empty;
        public string ContractType { get; set; } = string.Empty;
        public bool CcInterviewer { get; set; }
        public string AdditionalCcEmails { get; set; } = string.Empty;
    }

    public class OfferSnapshotDto
    {
        public string CandidateName { get; set; } = string.Empty;
        public string CandidateEmail { get; set; } = string.Empty;
        public string Position { get; set; } = string.Empty;
        public decimal Salary { get; set; }
        public string StartDate { get; set; } = string.Empty;
        public string ExpiryDate { get; set; } = string.Empty;
        public string ContractType { get; set; } = string.Empty;
        public bool CcInterviewer { get; set; }
        public string AdditionalCcEmails { get; set; } = string.Empty;
    }
}
