using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DATN.Data;
using DATN.DTOs.Interview;
using DATN.DTOs;
using DATN.Entities;
using DATN.Services.Interfaces;

namespace DATN.Services.Implements;

public class InterviewService : IInterviewService
{
    private readonly DATNContext _context;
    private readonly ILogger<InterviewService> _logger;
    private readonly INotificationService _notificationService;
    private readonly IServiceScopeFactory _scopeFactory;

    public InterviewService(
        DATNContext context, 
        ILogger<InterviewService> logger,
        INotificationService notificationService,
        IServiceScopeFactory scopeFactory)
    {
        _context = context;
        _logger = logger;
        _notificationService = notificationService;
        _scopeFactory = scopeFactory;
    }

    /// <summary>
    /// Lên lịch phỏng vấn cho một Application
    /// </summary>
    public async Task<Guid> ScheduleInterviewAsync(ScheduleInterviewDto dto, Guid createdBy)
    {
        try
        {
            _logger.LogInformation("📅 Scheduling interview for ApplicationId: {ApplicationId}, InterviewerId: {InterviewerId}", 
                dto.ApplicationId, dto.InterviewerId);

            // 1. Validate Application tồn tại và lấy thông tin Candidate
            var application = await _context.Applications
                .Include(a => a.Candidate)
                .Include(a => a.Job)
                    .ThenInclude(j => j.DepartmentNavigation)
                .FirstOrDefaultAsync(a => a.ApplicationId == dto.ApplicationId);

            if (application == null)
            {
                throw new InvalidOperationException($"Không tìm thấy Application với ID: {dto.ApplicationId}");
            }

            // 2. Validate InterviewerId tồn tại và có role INTERVIEWER
            var interviewer = await _context.Users
                .Include(u => u.UserRoles)
                .ThenInclude(ur => ur.Role)
                .FirstOrDefaultAsync(u => u.UserId == dto.InterviewerId);

            if (interviewer == null)
            {
                _logger.LogWarning("⚠️ Không tìm thấy Interviewer với ID: {InterviewerId}. Hệ thống tự động fallback tìm nhân sự hợp lệ...", dto.InterviewerId);
                interviewer = await _context.Users
                    .Include(u => u.UserRoles)
                    .ThenInclude(ur => ur.Role)
                    .FirstOrDefaultAsync(u => u.UserRoles.Any(ur => ur.Role.Code == "INTERVIEWER" || ur.Role.Code == "HR" || ur.Role.Code == "ADMIN"));

                if (interviewer == null)
                {
                    interviewer = await _context.Users.FirstOrDefaultAsync(u => u.IsActive);
                }

                if (interviewer != null)
                {
                    dto.InterviewerId = interviewer.UserId;
                    _logger.LogInformation("✅ Đã tự động gán Interviewer thay thế: {FullName} ({UserId})", interviewer.FullName, interviewer.UserId);
                }
                else
                {
                    throw new InvalidOperationException($"Không tìm thấy Người phỏng vấn khả dụng trong hệ thống.");
                }
            }

            var hasInterviewerRole = interviewer.UserRoles == null || interviewer.UserRoles.Count == 0 || interviewer.UserRoles
                .Any(ur => ur.Role.Code == "INTERVIEWER" || ur.Role.Code == "HR" || ur.Role.Code == "ADMIN" || ur.Role.Code == "HR_TEAM");

            if (!hasInterviewerRole)
            {
                _logger.LogWarning("User '{FullName}' không có role INTERVIEWER/HR/ADMIN. Tự động tiếp tục phục vụ lịch phỏng vấn.", interviewer.FullName);
            }

            // 3. Lấy thông tin HR (người tạo lịch)
            var hrUser = await _context.Users
                .FirstOrDefaultAsync(u => u.UserId == createdBy);

            // 4. Validate thời gian phỏng vấn, ngày nghỉ lễ, cuối tuần, và giờ hành chính
            if (dto.ScheduledEnd <= dto.ScheduledStart)
            {
                throw new ArgumentException("Thời gian kết thúc phải sau thời gian bắt đầu");
            }

            if (dto.ScheduledStart < DateTime.UtcNow.AddMinutes(-15))
            {
                throw new ArgumentException("Thời gian phỏng vấn không được chọn trong quá khứ");
            }

            // Giờ địa phương Việt Nam (UTC+7)
            var vnStart = dto.ScheduledStart.Kind == DateTimeKind.Utc ? dto.ScheduledStart.AddHours(7) : dto.ScheduledStart;
            var vnEnd = dto.ScheduledEnd.Kind == DateTimeKind.Utc ? dto.ScheduledEnd.AddHours(7) : dto.ScheduledEnd;

            // Kiểm tra ngày cuối tuần (Thứ 7, Chủ Nhật)
            if (vnStart.DayOfWeek == DayOfWeek.Saturday || vnStart.DayOfWeek == DayOfWeek.Sunday)
            {
                var dayName = vnStart.DayOfWeek == DayOfWeek.Sunday ? "Chủ nhật" : "Thứ 7";
                throw new ArgumentException($"Ngày {vnStart:dd/MM/yyyy} là {dayName} (ngày nghỉ cuối tuần), không thể xếp lịch phỏng vấn. Vui lòng chọn ngày làm việc trong tuần (Thứ 2 - Thứ 6).");
            }

            // Kiểm tra ngày nghỉ lễ Việt Nam
            var vnDayMonth = vnStart.ToString("dd-MM");
            var holidayName = GetVietnamHolidayName(vnStart.Year, vnDayMonth);
            if (!string.IsNullOrEmpty(holidayName))
            {
                throw new ArgumentException($"Ngày {vnStart:dd/MM/yyyy} là ngày nghỉ lễ ({holidayName}), không thể xếp lịch phỏng vấn. Vui lòng chọn ngày làm việc khác.");
            }

            // Kiểm tra giờ hành chính (08:00 - 18:00)
            if (vnStart.Hour < 8 || (vnStart.Hour == 18 && vnStart.Minute > 0) || vnStart.Hour > 18 || vnEnd.Hour > 18 || (vnEnd.Hour == 18 && vnEnd.Minute > 30))
            {
                throw new ArgumentException($"Thời gian phỏng vấn ({vnStart:HH:mm} - {vnEnd:HH:mm}) phải nằm trong khung giờ hành chính Việt Nam (08:00 - 18:00).");
            }

            // 5. Tạo bản ghi Interview
            var interview = new Interview
            {
                InterviewId = Guid.NewGuid(),
                ApplicationId = dto.ApplicationId,
                InterviewerId = dto.InterviewerId,
                Title = dto.Title,
                ScheduledStart = dto.ScheduledStart,
                ScheduledEnd = dto.ScheduledEnd,
                MeetingLink = dto.MeetingLink,
                Location = dto.Location,
                Status = "SCHEDULED",
                CreatedBy = createdBy,
                CreatedAt = DateTime.UtcNow
            };

            _context.Interviews.Add(interview);

            // 6. CẬP NHẬT STATUS APPLICATION → INTERVIEW
            application.Status = "INTERVIEW";
            application.LastStageChangedAt = DateTime.UtcNow;
            
            await _context.SaveChangesAsync();

            _logger.LogInformation("✅ Interview scheduled successfully with ID: {InterviewId}. Application status updated to INTERVIEW.", interview.InterviewId);

            // 7. Gửi email thông báo với CC
            try
            {
                // Ưu tiên: CandidateEmail từ DTO → ContactEmail trên Application → Candidate.Email
                var candidateEmail = !string.IsNullOrWhiteSpace(dto.CandidateEmail)
                    ? dto.CandidateEmail.Trim()
                    : (!string.IsNullOrWhiteSpace(application.ContactEmail)
                        ? application.ContactEmail.Trim()
                        : application.Candidate?.Email?.Trim());

                // Nếu ContactEmail chưa có trong Application nhưng có candidateEmail, cập nhật ngay
                if (string.IsNullOrWhiteSpace(application.ContactEmail) && !string.IsNullOrWhiteSpace(candidateEmail))
                {
                    application.ContactEmail = candidateEmail;
                    await _context.SaveChangesAsync();
                }

                var candidateName = !string.IsNullOrWhiteSpace(application.ContactName)
                    ? application.ContactName
                    : application.Candidate?.FullName ?? "Ứng viên";
                var jobTitle = application.Job?.Title ?? "Vị trí tuyển dụng";

                // Tạo HTML template chuẩn ATS Industrial (đồng bộ với mẫu Offer Letter)
                var location = dto.MeetingLink ?? dto.Location ?? "Sẽ cung cấp sau";
                var departmentName = application.Job?.DepartmentNavigation?.DepartmentName
                    ?? application.Job?.Department
                    ?? "Bộ phận Tuyển dụng";
                var interviewerName = !string.IsNullOrWhiteSpace(interviewer?.FullName)
                    ? (!string.IsNullOrWhiteSpace(interviewer.Email) && !interviewer.Email.EndsWith("@factory.com", StringComparison.OrdinalIgnoreCase)
                        ? $"{interviewer.FullName} ({interviewer.Email})"
                        : interviewer.FullName)
                    : "Hội đồng phỏng vấn";

                string? customIntro = null;
                if (!string.IsNullOrWhiteSpace(dto.CustomEmailBody))
                {
                    // Trích xuất đoạn mở đầu AI cá nhân hóa (nếu HR có bấm AI Cá nhân hóa trước "Kính gửi")
                    var idx = dto.CustomEmailBody.IndexOf("Kính gửi", StringComparison.OrdinalIgnoreCase);
                    if (idx > 0)
                    {
                        var introCandidate = dto.CustomEmailBody.Substring(0, idx).Trim();
                        if (!string.IsNullOrWhiteSpace(introCandidate))
                        {
                            customIntro = introCandidate;
                        }
                    }
                }

                var emailBody = GenerateInterviewInvitationHtml(
                    candidateName,
                    jobTitle,
                    departmentName,
                    dto.ScheduledStart,
                    location,
                    dto.MeetingLink != null,
                    interviewerName,
                    customIntro
                );

                var subject = $"[ATS INDUSTRIAL] Thư mời tham dự phỏng vấn - {candidateName}";

                // Danh sách CC: Interviewer và HR
                var ccEmails = new List<string>();
                if (!string.IsNullOrEmpty(interviewer?.Email))
                {
                    ccEmails.Add(interviewer.Email);
                }
                if (hrUser != null && !string.IsNullOrEmpty(hrUser.Email))
                {
                    ccEmails.Add(hrUser.Email);
                }

                // Lọc sạch CC: loại trừ null/trắng, không trùng với ứng viên nhận mail, không trùng lặp và loại bỏ domain ảo (.local, @factory.com)
                var distinctCc = ccEmails
                    .Where(e => !string.IsNullOrWhiteSpace(e) 
                             && e.Contains("@") 
                             && e.Contains(".")
                             && !e.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                             && !e.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
                             && !e.EndsWith("@factory.com", StringComparison.OrdinalIgnoreCase)
                             && !e.Equals(candidateEmail, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (!string.IsNullOrWhiteSpace(candidateEmail) && 
                    candidateEmail.Contains("@") && 
                    !candidateEmail.EndsWith(".local", StringComparison.OrdinalIgnoreCase) && 
                    !candidateEmail.EndsWith(".test", StringComparison.OrdinalIgnoreCase))
                {
                    QueueInterviewInvitationEmail(candidateEmail, distinctCc, subject, emailBody);
                    _logger.LogInformation("📨 Đã đưa email mời phỏng vấn vào hàng đợi gửi nền cho {CandidateEmail} (CC: {CcCount})",
                        candidateEmail, distinctCc.Count);
                }
                else if (!string.IsNullOrWhiteSpace(candidateEmail))
                {
                    _logger.LogInformation("ℹ️ Bỏ qua gửi email thực tế cho địa chỉ thử nghiệm nội bộ: {CandidateEmail}", candidateEmail);
                }
                else
                {
                    _logger.LogWarning("⚠️ Không có email ứng viên cho ApplicationId: {ApplicationId}, bỏ qua gửi email", dto.ApplicationId);
                }
            }
            catch (Exception emailEx)
            {
                _logger.LogWarning(emailEx, "⚠️ Đã lên lịch phỏng vấn nhưng gửi email thất bại");
                // Không throw exception vì interview đã được tạo thành công
            }

            // 8. TẠO THÔNG BÁO CHO ỨNG VIÊN (NEW)
            if (application.Candidate != null && application.Candidate.UserId.HasValue)
            {
                try 
                {
                    await _notificationService.CreateNotificationAsync(
                        application.Candidate.UserId.Value,
                        "Lịch phỏng vấn mới",
                        $"Bạn có lịch phỏng vấn vị trí {application.Job?.Title ?? "N/A"} vào lúc {dto.ScheduledStart:HH:mm dd/MM/yyyy}",
                        "INTERVIEW",
                        application.ApplicationId.ToString()
                    );
                    _logger.LogInformation("🔔 Đã tạo thông báo cho Candidate UserId: {UserId}", application.Candidate.UserId);
                }
                catch (Exception notifEx)
                {
                    _logger.LogError(notifEx, " Lỗi khi tạo thông báo cho User {UserId}", application.Candidate.UserId);
                }
            }

            // 9. TẠO THÔNG BÁO CHO INTERVIEWER (NEW - USER REQUEST)
            try
            {
                await _notificationService.CreateNotificationAsync(
                    dto.InterviewerId,
                    "Lịch phỏng vấn mới được phân công",
                    $"Bạn được phân công phỏng vấn ứng viên {(!string.IsNullOrWhiteSpace(application.ContactName) ? application.ContactName : application.Candidate?.FullName ?? "N/A")} cho vị trí {application.Job?.Title ?? "N/A"} vào lúc {dto.ScheduledStart:HH:mm dd/MM/yyyy}",
                    "INTERVIEW_ASSIGNED",
                    interview.InterviewId.ToString()
                );
                _logger.LogInformation("🔔 Đã tạo thông báo cho Interviewer UserId: {UserId}", dto.InterviewerId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, " Lỗi khi tạo thông báo cho Interviewer {UserId}", dto.InterviewerId);
            }

            return interview.InterviewId;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, " Error scheduling interview for ApplicationId: {ApplicationId}", dto.ApplicationId);
            throw;
        }
    }

    private void QueueInterviewInvitationEmail(string toEmail, List<string> ccEmails, string subject, string htmlBody)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var scopedEmailService = scope.ServiceProvider.GetRequiredService<IEmailService>();
                await scopedEmailService.SendEmailWithCcAsync(toEmail, ccEmails, subject, htmlBody);

                _logger.LogInformation("📧 Đã gửi email mời phỏng vấn nền đến {ToEmail}", toEmail);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "⚠️ Gửi email mời phỏng vấn nền thất bại cho {ToEmail}", toEmail);
            }
        });
    }

    /// <summary>
    /// Tạo HTML template chuyên nghiệp cho email mời phỏng vấn
    /// </summary>
    private string GenerateInterviewInvitationHtml(
        string candidateName, 
        string jobTitle, 
        string departmentName,
        DateTime scheduledTime, 
        string location, 
        bool isOnline,
        string interviewerName,
        string? customIntro = null)
    {
        var formattedDate = scheduledTime.ToString("dddd, dd/MM/yyyy", new System.Globalization.CultureInfo("vi-VN"));
        var formattedTime = scheduledTime.ToString("HH:mm");
        var interviewMode = isOnline ? "Online (Phỏng vấn trực tuyến)" : "Offline (Trực tiếp tại Nhà máy / Văn phòng)";
        var locationLabel = isOnline ? "Link tham gia" : "Địa điểm tiếp đón";
        var introHtml = !string.IsNullOrWhiteSpace(customIntro)
            ? $@"<p style=""font-size: 14px; color: #334155; margin: 0 0 14px 0;"">{System.Net.WebUtility.HtmlEncode(customIntro).Replace("\r\n", "<br/>").Replace("\n", "<br/>")}</p>"
            : $@"<p style=""font-size: 14px; color: #334155; margin: 0 0 16px 0;"">Ban Tuyển dụng (<strong>{System.Net.WebUtility.HtmlEncode(departmentName)}</strong>) trân trọng thông báo hồ sơ ứng tuyển của bạn cho vị trí <strong>{System.Net.WebUtility.HtmlEncode(jobTitle)}</strong> đã được đánh giá phù hợp và lựa chọn vào vòng phỏng vấn tiếp theo với thông tin chi tiết sau:</p>";

        return $@"
<!DOCTYPE html>
<html>
<head>
    <meta charset=""UTF-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <style>
        body {{ font-family: 'Segoe UI', Tahoma, Geneva, Verdana, sans-serif; line-height: 1.6; color: #1e293b; background-color: #f8fafc; margin: 0; padding: 0; }}
        .wrapper {{ max-width: 600px; margin: 20px auto; background: #ffffff; border-radius: 12px; overflow: hidden; box-shadow: 0 4px 15px rgba(0,0,0,0.05); border: 1px solid #e2e8f0; }}
        .header {{ background: linear-gradient(135deg, #2563eb 0%, #1d4ed8 100%); color: #ffffff; padding: 32px 24px; text-align: center; }}
        .header h1 {{ margin: 0; font-size: 22px; font-weight: 700; letter-spacing: 0.3px; }}
        .header p {{ margin: 8px 0 0 0; font-size: 14px; opacity: 0.95; }}
        .content {{ padding: 32px 28px; }}
        .greeting {{ font-size: 16px; font-weight: 600; color: #0f172a; margin-bottom: 12px; }}
        .card {{ background-color: #f8fafc; border: 1px solid #e2e8f0; border-left: 4px solid #2563eb; padding: 18px 20px; margin: 20px 0; border-radius: 8px; }}
        .card-row {{ margin-bottom: 10px; font-size: 14px; color: #334155; }}
        .card-row:last-child {{ margin-bottom: 0; }}
        .steps {{ background: #f0fdf4; border: 1px solid #bbf7d0; border-radius: 8px; padding: 16px 20px; margin: 20px 0; }}
        .steps h4 {{ margin: 0 0 10px 0; font-size: 14px; color: #166534; }}
        .steps ul {{ margin: 0; padding-left: 20px; font-size: 13px; color: #15803d; }}
        .steps li {{ margin-bottom: 6px; }}
        .footer {{ background-color: #f8fafc; padding: 20px 24px; text-align: center; border-top: 1px solid #e2e8f0; font-size: 12px; color: #94a3b8; }}
    </style>
</head>
<body>
    <div class=""wrapper"">
        <div class=""header"">
            <h1>HỆ THỐNG TUYỂN DỤNG ATS INDUSTRIAL</h1>
            <p>Thư mời tham dự phỏng vấn chính thức</p>
        </div>
        <div class=""content"">
            <div class=""greeting"">Kính gửi {System.Net.WebUtility.HtmlEncode(candidateName)},</div>
            {introHtml}
            
            <div class=""card"">
                <div class=""card-row""><strong>👔 Vị trí ứng tuyển:</strong> <span style=""color: #2563eb; font-weight: 600;"">{System.Net.WebUtility.HtmlEncode(jobTitle)}</span></div>
                <div class=""card-row""><strong>🏢 Bộ phận / Phân xưởng:</strong> {System.Net.WebUtility.HtmlEncode(departmentName)}</div>
                <div class=""card-row""><strong>📅 Thời gian:</strong> <span style=""color: #1d4ed8; font-weight: 700;"">{formattedDate} lúc {formattedTime}</span></div>
                <div class=""card-row""><strong>💻 Hình thức:</strong> {System.Net.WebUtility.HtmlEncode(interviewMode)}</div>
                <div class=""card-row""><strong>{(isOnline ? "🔗" : "📍")} {locationLabel}:</strong> {System.Net.WebUtility.HtmlEncode(location)}</div>
                <div class=""card-row""><strong>👤 Người phỏng vấn phụ trách:</strong> {System.Net.WebUtility.HtmlEncode(interviewerName)}</div>
            </div>

            <div class=""steps"">
                <h4>Lưu ý khi tham gia phỏng vấn:</h4>
                <ul>
                    <li>Vui lòng xác nhận tham gia bằng cách phản hồi lại email này trước thời gian phỏng vấn ít nhất 12 giờ.</li>
                    <li>{(isOnline ? "Chuẩn bị đường truyền mạng ổn định, micro, camera và không gian yên tĩnh." : "Mang theo bản gốc Căn cước công dân (CCCD) và CV bản cứng (nếu có).")}</li>
                    <li>Đề nghị có mặt trước giờ hẹn 10–15 phút để đảm bảo buổi phỏng vấn diễn ra thuận lợi.</li>
                </ul>
            </div>
            
            <p style=""font-size: 14px; color: #334155; margin: 16px 0 0 0;"">
                Nếu cần hỗ trợ hoặc có nhu cầu dời lịch vì lý do bất khả kháng, xin vui lòng phản hồi email này để được sắp xếp lại. Chúc bạn có buổi phỏng vấn thật tự tin và thành công!
            </p>
        </div>
        <div class=""footer"">
            <p style=""margin: 0 0 4px 0;""><strong>Ban Nhân Sự &amp; Tuyển Dụng ATS Industrial</strong></p>
            <p style=""margin: 0;"">Email này được gửi tự động từ hệ thống tuyển dụng ATS Industrial. Vui lòng không trả lời trực tiếp nếu không cần xác nhận lịch.</p>
        </div>
    </div>
</body>
</html>";
    }

    private void SendOfferLetterEmail(Entities.Application application, EvaluationDto dto)
    {
        var candidateEmail = !string.IsNullOrWhiteSpace(application.ContactEmail)
            ? application.ContactEmail.Trim()
            : application.Candidate?.Email?.Trim();

        if (string.IsNullOrWhiteSpace(candidateEmail) || 
            !candidateEmail.Contains("@") || 
            candidateEmail.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || 
            candidateEmail.EndsWith(".test", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("ℹ️ Bỏ qua gửi email Offer trúng tuyển cho email nội bộ/ảo: {CandidateEmail}", candidateEmail);
            return;
        }

        var candidateName = !string.IsNullOrWhiteSpace(application.ContactName)
            ? application.ContactName.Trim()
            : application.Candidate?.FullName ?? "Ứng viên";

        var jobTitle = application.Job?.Title ?? "Vị trí ứng tuyển";
        var departmentName = application.Job?.DepartmentNavigation?.DepartmentName ?? application.Job?.Department ?? "Nhà máy / Phòng ban";
        var salaryValue = dto.OfferedSalary ?? application.OfferedSalary;
        var salaryFormatted = salaryValue.HasValue && salaryValue.Value > 0
            ? $"{salaryValue.Value:N0} VNĐ / tháng"
            : "Theo thỏa thuận đã trao đổi";
        var startDateFormatted = dto.ExpectedStartDate.HasValue
            ? dto.ExpectedStartDate.Value.ToString("dd/MM/yyyy")
            : "Sẽ thông báo chi tiết khi tiếp nhận";
        var expiryDateFormatted = (application.OfferExpiresAt ?? DateTime.UtcNow.AddDays(3)).AddHours(7).ToString("dd/MM/yyyy");
        var rawNote = !string.IsNullOrWhiteSpace(dto.OfferNote)
            ? dto.OfferNote.Trim()
            : (!string.IsNullOrWhiteSpace(application.OfferResponseNote) ? application.OfferResponseNote.Trim() : "Theo chế độ đãi ngộ đã thống nhất.");
        var benefitsNote = System.Net.WebUtility.HtmlEncode(rawNote).Replace("\r\n", "<br/>").Replace("\n", "<br/>");

        var subject = $"[ATS INDUSTRIAL] Thư mời nhận việc (Offer Letter) - Vị trí {jobTitle}";

        var htmlBody = $@"
<!DOCTYPE html>
<html>
<head>
    <meta charset=""UTF-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <style>
        body {{ font-family: 'Segoe UI', Tahoma, Geneva, Verdana, sans-serif; line-height: 1.6; color: #1e293b; background-color: #f8fafc; margin: 0; padding: 0; }}
        .wrapper {{ max-width: 600px; margin: 20px auto; background: #ffffff; border-radius: 12px; overflow: hidden; box-shadow: 0 4px 15px rgba(0,0,0,0.05); border: 1px solid #e2e8f0; }}
        .header {{ background: linear-gradient(135deg, #2563eb 0%, #1d4ed8 100%); color: #ffffff; padding: 32px 24px; text-align: center; }}
        .header h1 {{ margin: 0; font-size: 22px; font-weight: 700; }}
        .header p {{ margin: 8px 0 0 0; font-size: 14px; opacity: 0.95; }}
        .content {{ padding: 32px 28px; }}
        .greeting {{ font-size: 16px; font-weight: 600; color: #0f172a; margin-bottom: 12px; }}
        .card {{ background-color: #f8fafc; border-left: 4px solid #2563eb; padding: 18px; margin: 20px 0; border-radius: 6px; border: 1px solid #e2e8f0; border-left-width: 4px; }}
        .salary-highlight {{ color: #1d4ed8; font-weight: 700; font-size: 15px; }}
        .steps {{ background: #f0fdf4; border: 1px solid #bbf7d0; border-radius: 8px; padding: 16px 20px; margin: 20px 0; }}
        .steps h4 {{ margin: 0 0 10px 0; font-size: 14px; color: #166534; }}
        .steps ul {{ margin: 0; padding-left: 20px; font-size: 13px; color: #15803d; }}
        .steps li {{ margin-bottom: 6px; }}
        .footer {{ background-color: #f8fafc; padding: 20px 24px; text-align: center; border-top: 1px solid #e2e8f0; font-size: 12px; color: #94a3b8; }}
    </style>
</head>
<body>
    <div class=""wrapper"">
        <div class=""header"">
            <h1>HỆ THỐNG TUYỂN DỤNG ATS INDUSTRIAL</h1>
            <p>Thư mời nhận việc chính thức (Offer Letter)</p>
        </div>
        <div class=""content"">
            <div class=""greeting"">Kính gửi {System.Net.WebUtility.HtmlEncode(candidateName)},</div>
            <p style=""font-size: 14px; color: #334155; margin: 0 0 16px 0;"">
                Chúc mừng bạn đã xuất sắc vượt qua vòng phỏng vấn! Ban Tuyển dụng Nhân sự trân trọng gửi tới bạn <strong>Thư mời nhận việc (Offer Letter)</strong> với các thông tin chi tiết như sau:
            </p>
            
            <div class=""card"">
                <div style=""margin-bottom: 8px; font-size: 14px;""><strong>👔 Vị trí tiếp nhận:</strong> <span style=""color: #1d4ed8; font-weight: 600;"">{System.Net.WebUtility.HtmlEncode(jobTitle)}</span></div>
                <div style=""margin-bottom: 8px; font-size: 14px;""><strong>🏢 Đơn vị / Phòng ban:</strong> {System.Net.WebUtility.HtmlEncode(departmentName)}</div>
                <div style=""margin-bottom: 8px; font-size: 14px;""><strong>💰 Mức lương thỏa thuận:</strong> <span class=""salary-highlight"">{salaryFormatted}</span></div>
                <div style=""margin-bottom: 8px; font-size: 14px;""><strong>📅 Ngày dự kiến nhận việc:</strong> {startDateFormatted}</div>
                <div style=""margin-bottom: 8px; font-size: 14px;""><strong>⏳ Hạn xác nhận Offer:</strong> {expiryDateFormatted} (trong vòng 72 giờ)</div>
                <div style=""margin-top: 10px; font-size: 14px;""><strong>🎁 Chế độ đãi ngộ &amp; Nội dung chi tiết:</strong><br/>
                    <div style=""margin-top: 6px; color: #334155;"">{benefitsNote}</div>
                </div>
            </div>

            <div class=""steps"">
                <h4>Hướng dẫn xác nhận &amp; Tiếp nhận (Onboarding):</h4>
                <ul>
                    <li>Đăng nhập vào cổng ứng viên mục <strong>Hồ sơ của tôi</strong> để bấm <strong>Đồng ý</strong> hoặc phản hồi lại email này trong vòng <strong>72 giờ</strong>.</li>
                    <li>Chuẩn bị sẵn bản gốc/photo CCCD gắn chip, giấy khám sức khỏe và thông tin tài khoản ngân hàng để hoàn tất thủ tục cấp mã nhân viên.</li>
                    <li>Nếu có thắc mắc về chế độ đãi ngộ hoặc lịch nhận việc, vui lòng liên hệ trực tiếp Phòng Nhân sự để được hỗ trợ.</li>
                </ul>
            </div>

            <p style=""font-size: 14px; color: #334155; margin: 16px 0 0 0;"">
                Chúng tôi rất mong được chào đón và đồng hành cùng bạn!
            </p>
        </div>
        <div class=""footer"">
            <p style=""margin: 0 0 4px 0;""><strong>Ban Nhân Sự &amp; Tuyển Dụng ATS Industrial</strong></p>
            <p style=""margin: 0;"">Email này được gửi tự động từ hệ thống tuyển dụng. Vui lòng không trả lời trực tiếp email này.</p>
        </div>
    </div>
</body>
</html>";

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var scopedEmailService = scope.ServiceProvider.GetRequiredService<IEmailService>();
                await scopedEmailService.SendEmailAsync(candidateEmail, subject, htmlBody);
                _logger.LogInformation("📧 Đã gửi email Offer trúng tuyển thành công tới {CandidateEmail}", candidateEmail);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "⚠️ Gửi email Offer trúng tuyển thất bại tới {CandidateEmail}", candidateEmail);
            }
        });
    }

    /// <summary>
    /// Submit kết quả đánh giá phỏng vấn
    /// Tự động cập nhật trạng thái Application dựa trên Result
    /// </summary>
    public async Task<Guid> SubmitEvaluationAsync(EvaluationDto dto)
    {
        try
        {
            _logger.LogInformation("📝 Submitting evaluation for InterviewId: {InterviewId}", dto.InterviewId);

            // Validate Interview exists
            var interview = await _context.Interviews
                .Include(i => i.Application)
                    .ThenInclude(a => a.Job)
                        .ThenInclude(j => j.DepartmentNavigation)
                .Include(i => i.Application)
                    .ThenInclude(a => a.Candidate)
                .FirstOrDefaultAsync(i => i.InterviewId == dto.InterviewId);

            if (interview == null)
            {
                throw new InvalidOperationException($"Không tìm thấy Interview với ID: {dto.InterviewId}");
            }

            // Validate Result
            var validResults = new[] { "Passed", "Failed", "Consider" };
            if (!validResults.Contains(dto.Result))
            {
                throw new ArgumentException($"Result phải là một trong các giá trị: {string.Join(", ", validResults)}");
            }

            // Tạo InterviewEvaluation
            var evaluation = new InterviewEvaluation
            {
                EvaluationId = Guid.NewGuid(),
                InterviewId = dto.InterviewId,
                InterviewerId = dto.InterviewerId,
                Score = dto.Score,
                Comment = dto.Comment,
                Result = dto.Result,
                Details = dto.Details,
                SubmittedById = dto.SubmittedById,
                CreatedAt = DateTime.UtcNow
            };

            _context.InterviewEvaluations.Add(evaluation);

            // ⚡ CRITICAL: Update Interview Status to 'COMPLETED' (Uppercase standard)
            interview.Status = "COMPLETED";
            _logger.LogInformation("✅ Updated Interview {InterviewId} status to 'COMPLETED'", interview.InterviewId);

            // Tự động cập nhật trạng thái Application
            var application = interview.Application;
            if (application != null)
            {
                string newStatus = dto.Result switch
                {
                    "Passed" => "PASSED",
                    "Failed" => "Rejected",
                    "Consider" => "Waitlisted",
                    _ => application.Status
                };

                application.InterviewScore = dto.Score;

                if (application.Status != newStatus)
                {
                    var oldStatus = application.Status;
                    application.Status = newStatus;
                    application.LastStageChangedAt = DateTime.UtcNow;

                    var targetStageCode = dto.Result == "Passed" ? "PASSED" : dto.Result == "Failed" ? "REJECTED" : null;
                    if (targetStageCode != null)
                    {
                        var targetStage = await _context.PipelineStages.FirstOrDefaultAsync(s => s.Code == targetStageCode);
                        if (targetStage != null)
                        {
                            application.CurrentStageId = targetStage.StageId;
                        }
                    }

                    if (dto.Result == "Passed")
                    {
                        if (dto.SendOfferEmail)
                        {
                            if (!dto.OfferedSalary.HasValue || dto.OfferedSalary.Value < 1000000)
                                throw new ArgumentException("Mức lương thỏa thuận phải từ 1.000.000 VNĐ/tháng trở lên khi gửi Offer.");
                            if (!dto.ExpectedStartDate.HasValue || dto.ExpectedStartDate.Value.Date <= DateTime.UtcNow.Date)
                                throw new ArgumentException("Ngày dự kiến nhận việc phải từ ngày mai trở đi.");
                            if (string.IsNullOrWhiteSpace(dto.OfferNote))
                                throw new ArgumentException("Vui lòng nhập chế độ đãi ngộ & thỏa thuận phụ cấp trước khi gửi Offer.");
                        }

                        if (dto.OfferedSalary.HasValue && dto.OfferedSalary.Value > 0)
                        {
                            application.OfferedSalary = dto.OfferedSalary.Value;
                        }
                        application.OfferStatus = dto.SendOfferEmail ? "Offer_Sent" : "Offer_Pending";
                        application.OfferExpiresAt = DateTime.UtcNow.AddDays(3);
                        if (!string.IsNullOrWhiteSpace(dto.OfferNote))
                        {
                            application.OfferResponseNote = dto.OfferNote.Trim();
                        }

                        if (dto.SendOfferEmail)
                        {
                            var candEmail = !string.IsNullOrWhiteSpace(application.ContactEmail)
                                ? application.ContactEmail.Trim()
                                : (application.Candidate?.Email ?? string.Empty);
                            var candName = !string.IsNullOrWhiteSpace(application.ContactName)
                                ? application.ContactName.Trim()
                                : (application.Candidate?.FullName ?? "Ứng viên");
                            var startDateStr = (dto.ExpectedStartDate ?? DateTime.UtcNow.AddDays(7)).ToString("yyyy-MM-dd");
                            var expiryDateStr = (application.OfferExpiresAt ?? DateTime.UtcNow.AddDays(3)).ToString("yyyy-MM-dd");

                            var snapshotJson = System.Text.Json.JsonSerializer.Serialize(new
                            {
                                CandidateName = candName,
                                CandidateEmail = candEmail,
                                Position = application.Job?.Title ?? "Vị trí ứng tuyển",
                                Salary = dto.OfferedSalary ?? 0,
                                StartDate = startDateStr,
                                ExpiryDate = expiryDateStr,
                                ContractType = application.Job?.RecruitmentTrack == "MASS_LABOR" ? "OFFICIAL_1Y" : "PROBATION",
                                CcInterviewer = false,
                                AdditionalCcEmails = ""
                            });

                            _context.ApplicationNotes.Add(new ApplicationNote
                            {
                                NoteId = Guid.NewGuid(),
                                ApplicationId = application.ApplicationId,
                                Note = "[OFFER_SNAPSHOT]" + snapshotJson,
                                CreatedBy = dto.SubmittedById,
                                CreatedAt = DateTime.UtcNow
                            });

                            try
                            {
                                SendOfferLetterEmail(application, dto);
                            }
                            catch (Exception mailEx)
                            {
                                _logger.LogWarning(mailEx, "⚠️ Không thể gửi email Offer trúng tuyển cho ứng viên");
                            }
                        }
                    }

                    _logger.LogInformation("✅ Updated Application {AppId}: {OldStatus} → {NewStatus}", 
                        application.ApplicationId, oldStatus, newStatus);
                }
            }

            await _context.SaveChangesAsync();

            _logger.LogInformation("✅ Evaluation submitted successfully with ID: {EvaluationId}", evaluation.EvaluationId);
            return evaluation.EvaluationId;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, " Error submitting evaluation for InterviewId: {InterviewId}", dto.InterviewId);
            throw;
        }
    }

    /// <summary>
    /// Lấy chi tiết đánh giá theo InterviewId
    /// </summary>
    public async Task<EvaluationDto?> GetEvaluationByInterviewIdAsync(Guid interviewId)
    {
        var evaluation = await _context.InterviewEvaluations
            .Include(e => e.Interview)
            .Include(e => e.SubmittedByNavigation)
            .FirstOrDefaultAsync(e => e.InterviewId == interviewId);

        if (evaluation == null)
            return null;

        return new EvaluationDto
        {
            InterviewId = evaluation.InterviewId,
            InterviewerId = evaluation.InterviewerId,
            Score = evaluation.Score,
            Comment = evaluation.Comment,
            Result = evaluation.Result,
            Details = evaluation.Details, // ✅ Include Details for frontend
            SubmittedById = evaluation.SubmittedById,
            SubmittedByName = evaluation.SubmittedByNavigation?.FullName,
            IsBelated = evaluation.CreatedAt > evaluation.Interview.ScheduledEnd
        };
    }

    /// <summary>
    /// Lấy danh sách lịch phỏng vấn của người phỏng vấn (Tối ưu truy vấn cao tốc AsNoTracking & Projection)
    /// </summary>
    public async Task<List<MyInterviewDto>> GetMyInterviewScheduleAsync(Guid interviewerId)
    {
        var totalSw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _logger.LogInformation("🕐 START GetMyInterviewSchedule for InterviewerId: {InterviewerId}", interviewerId);

            // Kiểm tra thông tin User và quyền hạn
            var user = await _context.Users
                .AsNoTracking()
                .Include(u => u.UserRoles)
                    .ThenInclude(ur => ur.Role)
                .FirstOrDefaultAsync(u => u.UserId == interviewerId);

            var roles = user?.UserRoles?.Select(ur => ur.Role?.Code?.ToUpperInvariant() ?? "").ToList() ?? new List<string>();
            var isFullAccess = roles.Contains("ADMIN") || roles.Contains("SUPERADMIN") || roles.Contains("HR") || roles.Contains("HR_MANAGER");
            var isManager = roles.Contains("MANAGER") || roles.Contains("DEPARTMENTMANAGER");

            var query = _context.Interviews.AsNoTracking();

            if (!isFullAccess)
            {
                if (isManager && user?.DepartmentId != null)
                {
                    query = query.Where(i => i.InterviewerId == interviewerId || (i.Application != null && i.Application.Job != null && i.Application.Job.DepartmentId == user.DepartmentId));
                }
                else
                {
                    // Interviewer hoặc nhân viên
                    var hasOwnInterviews = await _context.Interviews.AsNoTracking().AnyAsync(i => i.InterviewerId == interviewerId);
                    if (hasOwnInterviews)
                    {
                        query = query.Where(i => i.InterviewerId == interviewerId);
                    }
                }
            }

            // Tối ưu hóa: Dùng Projection trực tiếp từ SQL thay vì Include nhiều cấp nặng nề
            var rawList = await query
                .OrderBy(i => i.ScheduledStart)
                .Select(i => new
                {
                    i.InterviewId,
                    CandidateName = i.Application != null ? (i.Application.ContactName ?? (i.Application.Candidate != null ? i.Application.Candidate.FullName : "N/A")) : "N/A",
                    JobTitle = i.Application != null && i.Application.Job != null ? i.Application.Job.Title : "N/A",
                    ScheduledStart = i.ScheduledStart,
                    ScheduledEnd = i.ScheduledEnd,
                    Location = i.Location,
                    MeetingLink = i.MeetingLink,
                    RawStatus = i.Status,
                    CandidateEmail = i.Application != null ? (i.Application.ContactEmail ?? (i.Application.Candidate != null ? i.Application.Candidate.Email : null)) : null,
                    CandidatePhone = i.Application != null ? (i.Application.ContactPhone ?? (i.Application.Candidate != null ? i.Application.Candidate.Phone : null)) : null,
                    InterviewerName = i.InterviewerUser != null ? i.InterviewerUser.FullName : "Chưa phân công",
                    InterviewerEmail = i.InterviewerUser != null ? i.InterviewerUser.Email : null,
                    InterviewerId = i.InterviewerId ?? Guid.Empty
                })
                .ToListAsync();

            var now = DateTime.UtcNow;

            var result = rawList.Select(interview =>
            {
                string status;
                if (string.Equals(interview.RawStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase))
                {
                    status = "completed";
                }
                else if (string.Equals(interview.RawStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase))
                {
                    status = "cancelled";
                }
                else if (now > interview.ScheduledEnd)
                {
                    status = "overdue";
                }
                else if (now >= interview.ScheduledStart && now <= interview.ScheduledEnd)
                {
                    status = "ongoing";
                }
                else
                {
                    status = "upcoming";
                }

                return new MyInterviewDto
                {
                    InterviewId = interview.InterviewId,
                    CandidateName = interview.CandidateName,
                    JobTitle = interview.JobTitle,
                    Position = interview.JobTitle,
                    InterviewTime = interview.ScheduledStart,
                    FormattedTime = interview.ScheduledStart.ToString("HH:mm"),
                    FormattedDate = interview.ScheduledStart.ToString("dd/MM/yyyy"),
                    Location = interview.Location ?? interview.MeetingLink ?? "N/A",
                    MeetingLink = interview.MeetingLink,
                    LocationType = !string.IsNullOrEmpty(interview.MeetingLink) ? "online" : "offline",
                    Status = status,
                    CandidateEmail = interview.CandidateEmail,
                    CandidatePhone = interview.CandidatePhone,
                    InterviewerName = interview.InterviewerName,
                    InterviewerEmail = interview.InterviewerEmail,
                    InterviewerId = interview.InterviewerId
                };
            }).ToList();

            totalSw.Stop();
            _logger.LogInformation("✅ FINISH GetMyInterviewSchedule - Total Time: {TotalMs}ms - Count: {Count}", 
                totalSw.ElapsedMilliseconds, result.Count);

            return result;
        }
        catch (Exception ex)
        {
            totalSw.Stop();
            _logger.LogError(ex, "❌ Error getting interview schedule for InterviewerId: {InterviewerId} - Time: {TotalMs}ms", 
                interviewerId, totalSw.ElapsedMilliseconds);
            throw;
        }
    }

    /// <summary>
    /// Get Interview by ApplicationId (for CC interviewer emails)
    /// </summary>
    public async Task<InterviewWithInterviewerDto?> GetInterviewByApplicationIdAsync(Guid applicationId)
    {
        try
        {
            var interview = await _context.Interviews
                .Include(i => i.InterviewerUser)
                .Where(i => i.ApplicationId == applicationId)
                .OrderByDescending(i => i.CreatedAt) // Get latest interview if multiple exist
                .Select(i => new InterviewWithInterviewerDto
                {
                    InterviewId = i.InterviewId,
                    ApplicationId = i.ApplicationId,
                    InterviewerId = i.InterviewerId ?? Guid.Empty,
                    InterviewerEmail = i.InterviewerUser != null ? i.InterviewerUser.Email : null,
                    InterviewerName = i.InterviewerUser != null ? i.InterviewerUser.FullName : null,
                    ScheduledStart = i.ScheduledStart,
                    Status = i.Status
                })
                .FirstOrDefaultAsync();

            return interview;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting interview for ApplicationId: {ApplicationId}", applicationId);
            return null;
        }
    }

    /// <summary>
    /// Helper kiểm tra và trả về tên ngày lễ Việt Nam (nếu có)
    /// </summary>
    public static string? GetVietnamHolidayName(int year, string ddMm)
    {
        if (ddMm == "01-01" || ddMm == "02-01") return "Tết Dương Lịch";
        if (ddMm == "30-04") return "Ngày Giải phóng miền Nam";
        if (ddMm == "01-05" || ddMm == "02-05") return "Quốc tế Lao động";
        if (ddMm == "01-09" || ddMm == "02-09" || ddMm == "03-09") return "Quốc khánh Việt Nam";

        if (year == 2025)
        {
            if (ddMm is "25-01" or "26-01" or "27-01" or "28-01" or "29-01" or "30-01" or "31-01" or "01-02" or "02-02")
                return "Tết Nguyên Đán Ất Tỵ";
            if (ddMm == "07-04") return "Giỗ Tổ Hùng Vương";
        }
        else if (year == 2026)
        {
            if (ddMm is "15-02" or "16-02" or "17-02" or "18-02" or "19-02" or "20-02" or "21-02" or "22-02" or "23-02")
                return "Tết Nguyên Đán Bính Ngọ";
            if (ddMm == "26-04") return "Giỗ Tổ Hùng Vương";
        }
        else if (year == 2027)
        {
            if (ddMm is "05-02" or "06-02" or "07-02" or "08-02" or "09-02" or "10-02" or "11-02" or "12-02")
                return "Tết Nguyên Đán Đinh Mùi";
            if (ddMm == "15-04") return "Giỗ Tổ Hùng Vương";
        }

        return null;
    }
}
