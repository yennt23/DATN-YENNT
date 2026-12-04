namespace DATN.DTOs.Ai;

public class AiScreeningConfigDto
{
    public Guid JobId { get; set; }
    public int SkillsWeight { get; set; } = 40;
    public int ExperienceWeight { get; set; } = 30;
    public int HealthShiftWeight { get; set; } = 30;
}

public class CandidateScreeningResultDto
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CandidateName { get; set; } = "Ứng viên";
    public string Email { get; set; } = "";
    public string Phone { get; set; } = "";
    public string FileName { get; set; } = "";
    public int MatchingScore { get; set; }
    public int SkillsScore { get; set; }
    public int ExperienceScore { get; set; }
    public int HealthShiftScore { get; set; }
    public List<string> ExtractedSkills { get; set; } = new();
    public string SummaryReview { get; set; } = "";
    public List<string> Strengths { get; set; } = new();
    public List<string> Weaknesses { get; set; } = new();
    public string SuggestedRole { get; set; } = "";
    public bool IsQualified { get; set; } = true;
    /// <summary>Analyzed | Need_Manual_Review (PDF scan, không gửi AI) | AI_Unavailable (AI lỗi, điểm ước lượng) | Forwarded</summary>
    public string Status { get; set; } = "Analyzed";
    /// <summary>true khi văn bản gửi cho AI đã được ẩn danh (không gửi file PDF gốc)</summary>
    public bool IsPiiMasked { get; set; }
    /// <summary>Số trường dữ liệu cá nhân đã bị che trước khi gửi AI</summary>
    public int PiiRedactedCount { get; set; }

    /// <summary>Đường dẫn file CV gốc đã lưu trên máy chủ (chỉ HR/Admin xem để đối chiếu, KHÔNG gửi cho AI)</summary>
    public string? CvFileUrl { get; set; }
    /// <summary>Đúng văn bản đã ẩn danh được gửi cho AI – để HR/Admin kiểm tra AI đã nhận những gì</summary>
    public string? AiInputText { get; set; }
    /// <summary>Mã băm SHA-256 của nội dung gửi AI (cũng được ghi vào log máy chủ để đối chiếu)</summary>
    public string? AiInputSha256 { get; set; }
    /// <summary>Số lần che theo từng loại dữ liệu: NAME, EMAIL, PHONE, ADDRESS, DOB, CITIZEN_ID, SOCIAL_URL, DATE...</summary>
    public Dictionary<string, int> PiiRedactedByType { get; set; } = new();
    /// <summary>Các mục đã tự kiểm tra lại sau khi che (VD: "Không còn số điện thoại")</summary>
    public List<string> PiiVerifiedChecks { get; set; } = new();
    /// <summary>Dữ liệu cá nhân còn sót phát hiện được → CV bị chặn, không gửi AI</summary>
    public List<string> PiiResidualIssues { get; set; } = new();
    /// <summary>Lý do chuyển HR đánh giá thủ công</summary>
    public string? ManualReviewReason { get; set; }

    /// <summary>HR/Admin điều chỉnh điểm khi phát hiện AI đánh giá sai (null = giữ điểm AI)</summary>
    public int? HrOverrideScore { get; set; }
    /// <summary>Lý do điều chỉnh (bắt buộc khi có HrOverrideScore hoặc sửa thông tin liên hệ)</summary>
    public string? HrReviewNote { get; set; }
    /// <summary>true khi HR đã sửa họ tên / email / SĐT bóc tách tự động</summary>
    public bool ContactEditedByHr { get; set; }
}

public class ForwardToManagerRequestDto
{
    public List<string> CandidateIds { get; set; } = new();
    public List<CandidateScreeningResultDto>? Candidates { get; set; }
    public Guid JobId { get; set; }
    public string DepartmentCode { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>Người thực hiện chuyển hồ sơ (gán từ JWT ở controller, không nhận từ client)</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? ReviewedBy { get; set; }
}

public class ActiveCampaignDto
{
    public Guid JobId { get; set; }
    public string Title { get; set; } = "";
    public string Department { get; set; } = "";
    public string? DepartmentCode { get; set; }
    public int NumberOfPositions { get; set; }
    public string Location { get; set; } = "";
    public string Requirements { get; set; } = "";
}
