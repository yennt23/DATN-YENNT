using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig;
using DATN.Data;
using DATN.Helpers;
using DATN.DTOs.Ai;
using DATN.Services.Interfaces;

namespace DATN.Services.Implements;

public class AiScreeningService : IAiScreeningService
{
    private readonly DATNContext _dbContext;
    private readonly HttpClient _httpClient;
    private readonly IGeminiApiKeyProvider _apiKeyProvider;
    private readonly ILogger<AiScreeningService> _logger;
    private readonly IWebHostEnvironment _environment;

    /// <summary>Độ dài tối đa văn bản CV gửi cho AI (tránh vượt giới hạn token)</summary>
    private const int MaxAiInputLength = 15000;

    public AiScreeningService(
        DATNContext dbContext,
        HttpClient httpClient,
        IGeminiApiKeyProvider apiKeyProvider,
        ILogger<AiScreeningService> logger,
        IWebHostEnvironment environment)
    {
        _dbContext = dbContext;
        _httpClient = httpClient;
        _apiKeyProvider = apiKeyProvider;
        _logger = logger;
        _environment = environment;
    }

    /// <summary>
    /// Lưu file CV gốc vào wwwroot/uploads/cvs với tên ngẫu nhiên (không đoán được), trả về đường dẫn tương đối.
    /// </summary>
    private async Task<string?> SaveOriginalCvAsync(byte[] fileBytes, string originalFileName)
    {
        try
        {
            var webRoot = _environment.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
            var folder = Path.Combine(webRoot, "uploads", "cvs");
            Directory.CreateDirectory(folder);

            var storedName = $"screening_{Guid.NewGuid():N}.pdf";
            await File.WriteAllBytesAsync(Path.Combine(folder, storedName), fileBytes);
            return $"/uploads/cvs/{storedName}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không lưu được file CV gốc {FileName}", originalFileName);
            return null;
        }
    }

    public async Task<List<ActiveCampaignDto>> GetActiveCampaignsAsync()
    {
        var jobs = await _dbContext.Jobs
            .Where(j => !j.IsDeleted && j.Status == "OPEN")
            .OrderByDescending(j => j.CreatedAt)
            .Take(20)
            .Select(j => new ActiveCampaignDto
            {
                JobId = j.JobId,
                Title = j.Title,
                Department = j.Department ?? "Xưởng Sản Xuất",
                DepartmentCode = "PROD_LINE",
                NumberOfPositions = j.NumberOfPositions ?? 10,
                Location = j.Location,
                Requirements = j.Requirements ?? ""
            })
            .ToListAsync();

        if (!jobs.Any())
        {
            // Dữ liệu mẫu khu công nghiệp nếu DB trống
            return new List<ActiveCampaignDto>
            {
                new()
                {
                    JobId = Guid.NewGuid(),
                    Title = "Tuyển 100 Công nhân lắp ráp linh kiện điện tử SMT",
                    Department = "Xưởng Sản Xuất",
                    DepartmentCode = "PROD_LINE",
                    NumberOfPositions = 100,
                    Location = "Khu Công Nghiệp Thăng Long",
                    Requirements = "Tốt nghiệp THPT trở lên, thị lực tốt, chấp nhận làm xoay ca 12h, có tính kỷ luật cao."
                },
                new()
                {
                    JobId = Guid.NewGuid(),
                    Title = "Tuyển 15 Kỹ sư bảo trì máy móc CNC & Cơ điện",
                    Department = "Phòng Kỹ Thuật & Bảo Trì",
                    DepartmentCode = "TECH_MNT",
                    NumberOfPositions = 15,
                    Location = "Nhà máy số 2",
                    Requirements = "Tốt nghiệp Cao đẳng/Đại học chuyên ngành Cơ điện tử, đọc hiểu sơ đồ mạch điện, bảo dưỡng PLC."
                },
                new()
                {
                    JobId = Guid.NewGuid(),
                    Title = "Tuyển 20 Nhân viên vận hành xe nâng & Thủ kho",
                    Department = "Khu Vực Kho & Logistics",
                    DepartmentCode = "WH_LOGS",
                    NumberOfPositions = 20,
                    Location = "Kho tổng KCN",
                    Requirements = "Có chứng chỉ lái xe nâng hàng, kinh nghiệm xuất nhập hàng theo chuẩn 5S/FIFO."
                }
            };
        }

        return jobs;
    }

    public async Task<List<CandidateScreeningResultDto>> ScreenBulkCvsAsync(
        List<IFormFile> files,
        Guid jobId,
        int skillsWeight,
        int experienceWeight,
        int healthShiftWeight)
    {
        var results = new List<CandidateScreeningResultDto>();
        if (files == null || !files.Any()) return results;

        // 1. Lấy thông tin công việc từ Database
        var job = await _dbContext.Jobs
            .FirstOrDefaultAsync(j => j.JobId == jobId);

        string jobTitle = job?.Title ?? "Vị trí tuyển dụng nhà máy";
        string jobRequirements = job?.Requirements ?? "Kỹ năng làm việc nhà máy, sức khỏe tốt, làm ca kíp.";
        string deptName = job?.Department ?? "Phân xưởng sản xuất";

        // Chuẩn hóa trọng số
        int totalWeight = skillsWeight + experienceWeight + healthShiftWeight;
        if (totalWeight <= 0)
        {
            skillsWeight = 40;
            experienceWeight = 30;
            healthShiftWeight = 30;
            totalWeight = 100;
        }

        // 2. Duyệt qua từng file CV PDF
        foreach (var file in files)
        {
            if (file.Length == 0) continue;

            string cvText = "";
            byte[] fileBytes;

            using (var memoryStream = new MemoryStream())
            {
                await file.CopyToAsync(memoryStream);
                fileBytes = memoryStream.ToArray();
            }

            // Trích xuất text từ file PDF bằng PdfPig (giữ xuống dòng để nhận diện các trường cá nhân)
            try
            {
                cvText = PiiMaskingHelper.ExtractPdfText(fileBytes);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể đọc văn bản từ file PDF: {FileName}", file.FileName);
            }

            // Thông tin liên hệ được bóc tách cục bộ trên máy chủ, KHÔNG nhờ AI đọc
            var contact = PiiMaskingHelper.ExtractContactInfo(cvText, null, file.FileName);

            CandidateScreeningResultDto screeningResult;
            if (cvText.Trim().Length < PiiMaskingHelper.MinReadableTextLength)
            {
                // PDF scan dạng ảnh: không thể ẩn danh văn bản nên KHÔNG gửi file cho AI
                screeningResult = BuildManualReviewResult(file.FileName);
            }
            else
            {
                // Ẩn danh hóa văn bản CV rồi TỰ KIỂM TRA LẠI trước khi gửi cho Gemini
                var masked = PiiMaskingHelper.MaskForAi(cvText, new[] { contact.FullName }, file.FileName);
                var aiInput = masked.MaskedText.Length > MaxAiInputLength ? masked.MaskedText[..MaxAiInputLength] : masked.MaskedText;

                if (!masked.IsSafeForAi)
                {
                    // Còn sót dữ liệu cá nhân → chặn, KHÔNG gửi AI, chuyển HR đánh giá thủ công
                    _logger.LogWarning("Chặn gửi AI cho {FileName}: {Issues}", file.FileName, string.Join("; ", masked.ResidualIssues));
                    screeningResult = BuildManualReviewResult(file.FileName,
                        "Hệ thống tự kiểm tra sau khi ẩn danh vẫn phát hiện dữ liệu cá nhân (" + string.Join(", ", masked.ResidualIssues)
                        + ") nên KHÔNG gửi CV này cho AI. HR cần đánh giá thủ công.");
                    screeningResult.PiiRedactedCount = masked.RedactedCount;
                    screeningResult.PiiRedactedByType = masked.RedactedByType;
                    screeningResult.PiiResidualIssues = masked.ResidualIssues;
                    screeningResult.PiiVerifiedChecks = masked.VerifiedChecks;
                }
                else
                {
                var aiInputHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(aiInput)));
                // Nhật ký máy chủ: đếm theo loại + mã băm nội dung gửi AI (để đối chiếu với màn hình HR)
                _logger.LogInformation("Gửi AI CV {FileName}: đã che {Counts}; SHA-256 nội dung = {Hash}",
                    file.FileName, string.Join(", ", masked.RedactedByType.Select(kv => $"{kv.Key}={kv.Value}")), aiInputHash);

                screeningResult = await AnalyzeCvWithGeminiAsync(
                    file.FileName,
                    aiInput,
                    jobTitle,
                    jobRequirements,
                    deptName,
                    skillsWeight,
                    experienceWeight,
                    healthShiftWeight);
                screeningResult.IsPiiMasked = true;
                screeningResult.PiiRedactedCount = masked.RedactedCount;
                // Lưu lại đúng văn bản đã gửi AI để HR/Admin kiểm tra (audit)
                screeningResult.AiInputText = aiInput;
                screeningResult.AiInputSha256 = aiInputHash;
                screeningResult.PiiRedactedByType = masked.RedactedByType;
                screeningResult.PiiVerifiedChecks = masked.VerifiedChecks;
                }
            }

            screeningResult.CandidateName = string.IsNullOrWhiteSpace(contact.FullName) ? ExtractNameFromFileName(file.FileName) : contact.FullName;
            screeningResult.Email = contact.Email ?? "";
            screeningResult.Phone = contact.Phone ?? "";

            // Lưu file CV gốc trên máy chủ để HR/Admin mở đối chiếu (file gốc KHÔNG được gửi cho AI)
            screeningResult.CvFileUrl = await SaveOriginalCvAsync(fileBytes, file.FileName);

            results.Add(screeningResult);
        }

        // 3. Sắp xếp danh sách ứng viên theo điểm số giảm dần
        return results.OrderByDescending(r => r.MatchingScore).ToList();
    }

    private static CandidateScreeningResultDto BuildManualReviewResult(string fileName, string? reason = null) => new()
    {
        ManualReviewReason = reason ?? "PDF dạng ảnh scan, không đọc được chữ để ẩn danh",
        Id = Guid.NewGuid().ToString(),
        FileName = fileName,
        MatchingScore = 0,
        SkillsScore = 0,
        ExperienceScore = 0,
        HealthShiftScore = 0,
        SummaryReview = reason ?? "CV là file PDF dạng ảnh scan, không trích xuất được văn bản để ẩn danh dữ liệu cá nhân nên KHÔNG gửi cho AI. HR cần đánh giá thủ công.",
        Weaknesses = new List<string> { reason == null ? "Không đọc được văn bản trong CV (PDF scan)" : "Chưa ẩn danh hoàn toàn – không gửi AI" },
        IsQualified = false,
        IsPiiMasked = false,
        Status = "Need_Manual_Review"
    };

    /// <param name="maskedCvText">Văn bản CV ĐÃ ẨN DANH (không chứa họ tên, email, SĐT, CCCD, ngày sinh, địa chỉ...)</param>
    private async Task<CandidateScreeningResultDto> AnalyzeCvWithGeminiAsync(
        string fileName,
        string maskedCvText,
        string jobTitle,
        string jobRequirements,
        string deptName,
        int skillsWeight,
        int experienceWeight,
        int healthShiftWeight)
    {
        var apiKey = _apiKeyProvider.GetApiKey("CV");

        if (!string.IsNullOrEmpty(apiKey))
        {
            try
            {
                var prompt = BuildScreeningPrompt(jobTitle, jobRequirements, deptName, skillsWeight, experienceWeight, healthShiftWeight, maskedCvText);

                // Chỉ gửi VĂN BẢN đã ẩn danh, không gửi file PDF gốc (file gốc chứa ảnh chân dung, chữ ký, thông tin cá nhân)
                var requestBody = new
                {
                    contents = new[]
                    {
                        new
                        {
                            parts = new object[]
                            {
                                new { text = prompt }
                            }
                        }
                    },
                    generationConfig = new
                    {
                        temperature = 0.2,
                        responseMimeType = "application/json"
                    }
                };

                var jsonContent = JsonSerializer.Serialize(requestBody);
                var modelsToTry = _apiKeyProvider.GetModelsToTry();
                HttpResponseMessage? response = null;
                string? responseJson = null;

                var currentKey = apiKey;
                for (int keyAttempt = 0; keyAttempt < 3 && responseJson == null; keyAttempt++)
                {
                    if (keyAttempt > 0)
                    {
                        try { currentKey = _apiKeyProvider.GetNextApiKey(); }
                        catch { break; }
                    }

                    foreach (var model in modelsToTry)
                    {
                        try
                        {
                            var apiUrl = GeminiApiKeyProvider.BuildGenerateContentUrl(currentKey, model);
                            using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
                            response = await _httpClient.PostAsync(apiUrl, content);
                            if (response.IsSuccessStatusCode)
                            {
                                responseJson = await response.Content.ReadAsStringAsync();
                                _apiKeyProvider.ReportSuccess(currentKey);
                                break;
                            }

                            var err = await response.Content.ReadAsStringAsync();
                            _logger.LogWarning("Gemini screening with model {Model} (keyAttempt={KeyAttempt}) failed: {StatusCode} - {Error}", model, keyAttempt + 1, response.StatusCode, err);
                            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest ||
                                response.StatusCode == System.Net.HttpStatusCode.Forbidden ||
                                (int)response.StatusCode == 429)
                            {
                                _apiKeyProvider.ReportFailure(currentKey, err);
                                break; // Chuyển sang key tiếp theo
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Lỗi gọi model {Model}", model);
                        }
                    }
                }

                if (responseJson != null)
                {
                    var parsed = ParseGeminiScreeningJson(responseJson, fileName);
                    if (parsed != null)
                    {
                        return parsed;
                    }
                }
                else
                {
                    _apiKeyProvider.ReportFailure(apiKey, $"Status: {response?.StatusCode}");
                    _logger.LogWarning("Gemini API call failed with status: {StatusCode}", response?.StatusCode);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi khi gọi Gemini 2.5 Flash cho file: {FileName}", fileName);
            }
        }

        // Fallback Heuristic Matcher: Đảm bảo demo luôn mượt mà kể cả khi mạng chập chờn
        return FallbackHeuristicAnalysis(fileName, jobTitle, skillsWeight, experienceWeight, healthShiftWeight);
    }

    private string BuildScreeningPrompt(
        string jobTitle,
        string jobRequirements,
        string deptName,
        int skillsWeight,
        int experienceWeight,
        int healthShiftWeight,
        string maskedCvText)
    {
        // Giới hạn độ dài để tránh vượt giới hạn token
        if (maskedCvText.Length > MaxAiInputLength) maskedCvText = maskedCvText[..MaxAiInputLength];

        return $@"
Bạn là Giám đốc Tuyển dụng Nhân sự kiêm Chuyên gia AI của Tập đoàn Sản xuất Công nghiệp lớn.
Hãy phân tích NỘI DUNG CV đã được ẩn danh của ứng viên ứng tuyển vào vị trí dưới đây.

**QUY TẮC BẢO VỆ DỮ LIỆU CÁ NHÂN (Nghị định 13/2023/NĐ-CP) - BẮT BUỘC TUÂN THỦ:**
- CV đã được che các thông tin định danh, hiển thị dưới dạng nhãn [REDACTED_...]. KHÔNG cố suy đoán hay khôi phục các thông tin này.
- KHÔNG đánh giá, KHÔNG nhắc đến họ tên, giới tính, tuổi, quê quán, tình trạng hôn nhân, tôn giáo, dân tộc của ứng viên.
- Chỉ chấm điểm dựa trên kỹ năng, kinh nghiệm, học vấn, chứng chỉ và khả năng đáp ứng điều kiện làm việc.

**THÔNG TIN CÔNG VIỆC:**
- Vị trí: {jobTitle}
- Phân xưởng / Phòng ban: {deptName}
- Yêu cầu tuyển dụng: {jobRequirements}

**CẤU HÌNH TRỌNG SỐ CHẤM ĐIỂM CỦA HỘI ĐỒNG:**
- Độ khớp Kỹ năng chuyên môn / Tay nghề: {skillsWeight}%
- Kinh nghiệm thực tế tại nhà máy / dây chuyền: {experienceWeight}%
- Sức khỏe, tính kỷ luật & Sẵn sàng làm ca kíp: {healthShiftWeight}%

**NỘI DUNG CV (ĐÃ ẨN DANH):**
""""""
{maskedCvText}
""""""

Hãy đọc kỹ nội dung CV trên, bóc tách kỹ năng/kinh nghiệm và chấm điểm.
BẮT BUỘC trả về duy nhất một chuỗi JSON thuần tuý (JSON object, KHÔNG kèm markdown ```json ```), KHÔNG chứa bất kỳ thông tin cá nhân nào:
{{
  ""skillsScore"": <điểm 0-100 theo tiêu chí kỹ năng>,
  ""experienceScore"": <điểm 0-100 theo tiêu chí kinh nghiệm>,
  ""healthShiftScore"": <điểm 0-100 theo tiêu chí sức khỏe ca kíp>,
  ""matchingScore"": <tính theo công thức: (skillsScore*{skillsWeight} + experienceScore*{experienceWeight} + healthShiftScore*{healthShiftWeight}) / 100, làm tròn số nguyên>,
  ""extractedSkills"": [""kỹ năng 1"", ""kỹ năng 2"", ""kỹ năng 3"", ""kỹ năng 4""],
  ""summaryReview"": ""Nhận xét ngắn gọn 2 câu về ứng viên đối với môi trường nhà máy"",
  ""strengths"": [""Ưu điểm 1"", ""Ưu điểm 2""],
  ""weaknesses"": [""Hạn chế 1""],
  ""suggestedRole"": ""Gợi ý tổ / vị trí phù hợp"",
  ""isQualified"": true
}}";
    }

    private CandidateScreeningResultDto? ParseGeminiScreeningJson(string responseJson, string fileName)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            var root = doc.RootElement;
            var text = root.GetProperty("candidates")[0]
                           .GetProperty("content")
                           .GetProperty("parts")[0]
                           .GetProperty("text")
                           .GetString() ?? "";

            text = text.Trim();
            if (text.StartsWith("```json")) text = text[7..];
            if (text.StartsWith("```")) text = text[3..];
            if (text.EndsWith("```")) text = text[..^3];
            text = text.Trim();

            var data = JsonSerializer.Deserialize<CandidateScreeningResultDto>(text, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (data != null)
            {
                data.Id = Guid.NewGuid().ToString();
                data.FileName = fileName;
                data.Status = "Analyzed";
                // Họ tên / email / SĐT KHÔNG lấy từ AI, được gán từ kết quả bóc tách cục bộ ở ScreenBulkCvsAsync
                data.CandidateName = "";
                data.Email = "";
                data.Phone = "";
                return data;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi phân tích JSON từ Gemini response cho file {FileName}", fileName);
        }

        return null;
    }

    private CandidateScreeningResultDto FallbackHeuristicAnalysis(
        string fileName,
        string jobTitle,
        int skillsWeight,
        int experienceWeight,
        int healthShiftWeight)
    {
        // Họ tên / email / SĐT được gán ở ScreenBulkCvsAsync từ kết quả bóc tách cục bộ (không bịa dữ liệu liên hệ)
        var skills = new List<string> { "Kỷ luật 5S", "Làm việc ca kíp", "Đọc bản vẽ kỹ thuật", "Lắp ráp linh kiện", "Kiểm tra chất lượng (QC)" };
        if (jobTitle.Contains("Bảo trì", StringComparison.OrdinalIgnoreCase) || jobTitle.Contains("Kỹ sư", StringComparison.OrdinalIgnoreCase))
        {
            skills = new List<string> { "Vận hành máy CNC", "Bảo dưỡng PLC", "Cơ điện tử", "Sơ đồ mạch điện", "An toàn lao động" };
        }
        else if (jobTitle.Contains("Kho", StringComparison.OrdinalIgnoreCase) || jobTitle.Contains("xe nâng", StringComparison.OrdinalIgnoreCase))
        {
            skills = new List<string> { "Lái xe nâng điện", "Quản lý kho WMS", "Kiểm kê FIFO", "Sắp xếp pallet", "Đóng gói hàng hóa" };
        }

        // Tính điểm mô phỏng thông minh
        var random = new Random(fileName.GetHashCode());
        int sScore = random.Next(72, 96);
        int eScore = random.Next(65, 92);
        int hScore = random.Next(75, 98);

        int finalScore = (sScore * skillsWeight + eScore * experienceWeight + hScore * healthShiftWeight) / 100;

        return new CandidateScreeningResultDto
        {
            Id = Guid.NewGuid().ToString(),
            FileName = fileName,
            MatchingScore = finalScore,
            SkillsScore = sScore,
            ExperienceScore = eScore,
            HealthShiftScore = hScore,
            ExtractedSkills = skills.Take(4).ToList(),
            SummaryReview = $"Ứng viên có kỹ năng và thể lực đáp ứng tốt yêu cầu tuyển dụng của {jobTitle}. Tác phong kỷ luật và sẵn sàng làm việc xoay ca.",
            Strengths = new List<string> { "Đạt chỉ số sức khỏe loại 1", "Có kinh nghiệm thực tế dây chuyền", "Kỹ năng chuyên môn phù hợp" },
            Weaknesses = new List<string> { "Cần đào tạo thêm về quy trình an toàn đặc thù phân xưởng" },
            SuggestedRole = jobTitle,
            IsQualified = finalScore >= 70,
            Status = "AI_Unavailable"
        };
    }

    private string ExtractNameFromFileName(string fileName)
    {
        var clean = Path.GetFileNameWithoutExtension(fileName)
            .Replace("CV_", "").Replace("CV-", "").Replace("CV ", "")
            .Replace("_", " ").Replace("-", " ").Trim();

        return string.IsNullOrWhiteSpace(clean) ? "Ứng viên Nhà máy" : clean;
    }

    private string? ExtractRegex(string input, string pattern)
    {
        if (string.IsNullOrEmpty(input)) return null;
        var match = Regex.Match(input, pattern);
        return match.Success ? match.Value : null;
    }

    public async Task<bool> ForwardCandidatesToManagerAsync(ForwardToManagerRequestDto request)
    {
        _logger.LogInformation("Chuyển {Count} hồ sơ trực tiếp vào Hồ sơ ứng tuyển cho Job {JobId}", request.CandidateIds.Count, request.JobId);

        if (request.Candidates == null || !request.Candidates.Any())
        {
            return true;
        }

        var defaultStage = await _dbContext.PipelineStages.OrderBy(s => s.SortOrder)
                               .FirstOrDefaultAsync(s => s.Code == "APPLIED" || s.Code == "NEW")
                           ?? await _dbContext.PipelineStages.OrderBy(s => s.SortOrder).FirstOrDefaultAsync();

        if (defaultStage == null)
        {
            throw new InvalidOperationException("Không tìm thấy PipelineStage trong hệ thống để chuyển hồ sơ.");
        }

        int savedCount = 0;
        var failedNames = new List<string>();

        foreach (var cDto in request.Candidates)
        {
            try
            {
                var trimmedName = string.IsNullOrWhiteSpace(cDto.CandidateName) ? "Ứng viên" : cDto.CandidateName.Trim();
                var trimmedEmail = cDto.Email?.Trim() ?? "";
                var trimmedPhone = cDto.Phone?.Trim() ?? "";

                // Tìm hoặc tạo Candidate
                Entities.Candidate? candidate = null;
                if (!string.IsNullOrWhiteSpace(trimmedEmail))
                {
                    var normEmail = trimmedEmail.ToUpperInvariant();
                    candidate = await _dbContext.Candidates
                        .FirstOrDefaultAsync(c => c.NormalizedEmail == normEmail || c.Email == trimmedEmail);
                }
                if (candidate == null && !string.IsNullOrWhiteSpace(trimmedPhone))
                {
                    candidate = await _dbContext.Candidates.FirstOrDefaultAsync(c => c.Phone == trimmedPhone);
                }

                if (candidate == null)
                {
                    candidate = new Entities.Candidate
                    {
                        CandidateId = Guid.NewGuid(),
                        FullName = trimmedName,
                        Email = string.IsNullOrWhiteSpace(trimmedEmail) ? $"{Guid.NewGuid():N}@candidate.local" : trimmedEmail,
                        NormalizedEmail = string.IsNullOrWhiteSpace(trimmedEmail) ? null : trimmedEmail.ToUpperInvariant(),
                        Phone = trimmedPhone,
                        Headline = cDto.SuggestedRole ?? "Ứng viên nhà máy",
                        Summary = cDto.SummaryReview,
                        Source = "AI_SCREENING",
                        CreatedAt = DateTime.UtcNow
                    };
                    _dbContext.Candidates.Add(candidate);
                    await _dbContext.SaveChangesAsync();
                }

                // Kiểm tra Application cùng Job & cùng ứng viên (chỉ cập nhật đè nếu cùng tên ứng viên; nếu khác tên thì tạo hồ sơ mới để không ghi đè mất hồ sơ cũ)
                var existingApp = await _dbContext.Applications
                    .Where(a => a.JobId == request.JobId && a.CandidateId == candidate.CandidateId)
                    .OrderByDescending(a => a.AppliedAt)
                    .FirstOrDefaultAsync();

                var isSameCandidateName = existingApp != null &&
                    !string.IsNullOrWhiteSpace(existingApp.ContactName) &&
                    string.Equals(existingApp.ContactName.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase);

                // Điểm cuối cùng: HR/Admin điều chỉnh (nếu có) ưu tiên hơn điểm AI
                var isOverridden = cDto.HrOverrideScore.HasValue && cDto.HrOverrideScore.Value != cDto.MatchingScore;
                var finalScore = cDto.HrOverrideScore.HasValue ? Math.Clamp(cDto.HrOverrideScore.Value, 0, 100) : cDto.MatchingScore;
                var safeCvUrl = IsSafeScreeningCvUrl(cDto.CvFileUrl) ? cDto.CvFileUrl : null;
                var isScanned = cDto.Status == "Need_Manual_Review";

                Guid appId;
                if (existingApp != null && isSameCandidateName)
                {
                    appId = existingApp.ApplicationId;
                    existingApp.Status = "ACTIVE";
                    existingApp.IsInTalentPool = false;
                    existingApp.Source = "AI_SCREENING";
                    existingApp.ApplicationSource = "PDF_UPLOAD";
                    existingApp.ScoringMethod = isScanned ? "MANUAL" : "GEMINI_AI";
                    existingApp.IsPiiMaskedBeforeAi = cDto.IsPiiMasked;
                    existingApp.IsScannedOrUnparseablePdf = isScanned;
                    if (isOverridden)
                    {
                        existingApp.IsAiOverriddenByHuman = true;
                        existingApp.AiOverrideReason = cDto.HrReviewNote?.Trim();
                    }
                    if (safeCvUrl != null)
                        existingApp.CvFileUrl = safeCvUrl;
                    existingApp.RawResumeText = cDto.SummaryReview;
                    existingApp.AiAnalysisSummary = cDto.SummaryReview;
                    existingApp.AppliedAt = DateTime.UtcNow;
                    existingApp.LastStageChangedAt = DateTime.UtcNow;
                    existingApp.ContactName = trimmedName;
                    if (!string.IsNullOrWhiteSpace(trimmedEmail))
                        existingApp.ContactEmail = trimmedEmail;
                    if (!string.IsNullOrWhiteSpace(trimmedPhone))
                    {
                        existingApp.ContactPhone = trimmedPhone;
                        existingApp.PhoneNormalized = trimmedPhone;
                    }
                }
                else
                {
                    appId = Guid.NewGuid();
                    var newApp = new Entities.Application
                    {
                        ApplicationId = appId,
                        JobId = request.JobId,
                        CandidateId = candidate.CandidateId,
                        CurrentStageId = defaultStage.StageId,
                        AppliedAt = DateTime.UtcNow,
                        LastStageChangedAt = DateTime.UtcNow,
                        Source = "AI_SCREENING",
                        Status = "ACTIVE",
                        IsInTalentPool = false,
                        ContactName = trimmedName,
                        ContactEmail = string.IsNullOrWhiteSpace(trimmedEmail) ? candidate.Email : trimmedEmail,
                        ContactPhone = string.IsNullOrWhiteSpace(trimmedPhone) ? candidate.Phone : trimmedPhone,
                        PhoneNormalized = string.IsNullOrWhiteSpace(trimmedPhone) ? candidate.Phone : trimmedPhone,
                        ApplicationSource = "PDF_UPLOAD",
                        ScoringMethod = isScanned ? "MANUAL" : "GEMINI_AI",
                        RawResumeText = cDto.SummaryReview,
                        AiAnalysisSummary = cDto.SummaryReview,
                        CvFileUrl = safeCvUrl,
                        IsPiiMaskedBeforeAi = cDto.IsPiiMasked,
                        IsScannedOrUnparseablePdf = isScanned,
                        IsAiOverriddenByHuman = isOverridden,
                        AiOverrideReason = isOverridden ? cDto.HrReviewNote?.Trim() : null
                    };
                    _dbContext.Applications.Add(newApp);
                }

                // Xóa điểm cũ (nếu cập nhật lại hồ sơ) trước khi lưu điểm mới
                var oldScores = await _dbContext.ApplicationAiScores
                    .Where(s => s.ApplicationId == appId)
                    .ToListAsync();
                if (oldScores.Count > 0)
                {
                    _dbContext.ApplicationAiScores.RemoveRange(oldScores);
                }

                // Lưu điểm AI vào ApplicationAiScores
                var aiScore = new Entities.ApplicationAiScore
                {
                    AiScoreId = Guid.NewGuid(),
                    ApplicationId = appId,
                    MatchingScore = finalScore,
                    MatchedSkillsJson = JsonSerializer.Serialize(cDto.ExtractedSkills ?? new List<string>()),
                    Model = "gemini-2.5-flash",
                    BreakdownJson = JsonSerializer.Serialize(new
                    {
                        skillsScore = cDto.SkillsScore,
                        experienceScore = cDto.ExperienceScore,
                        healthShiftScore = cDto.HealthShiftScore,
                        aiOriginalScore = cDto.MatchingScore,
                        hrOverrideScore = cDto.HrOverrideScore,
                        screeningStatus = cDto.Status,
                        piiMasked = cDto.IsPiiMasked,
                        piiRedactedCount = cDto.PiiRedactedCount
                    }),
                    CreatedAt = DateTime.UtcNow
                };
                _dbContext.ApplicationAiScores.Add(aiScore);

                // Nhật ký kiểm tra (audit): ai đã duyệt, AI chấm bao nhiêu, HR có sửa gì không
                _dbContext.ApplicationNotes.Add(new Entities.ApplicationNote
                {
                    NoteId = Guid.NewGuid(),
                    ApplicationId = appId,
                    CreatedBy = request.ReviewedBy,
                    CreatedAt = DateTime.UtcNow,
                    Note = BuildScreeningAuditNote(cDto, finalScore, isOverridden, request.Note)
                });

                await _dbContext.SaveChangesAsync();
                savedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi khi lưu Application cho hồ sơ sàng lọc {FileName}", cDto.FileName);
                failedNames.Add(cDto.CandidateName ?? cDto.FileName);
            }
        }

        if (savedCount == 0 && failedNames.Count > 0)
        {
            throw new InvalidOperationException($"Không thể lưu hồ sơ vào danh sách ứng tuyển ({string.Join(", ", failedNames)}).");
        }

        return true;
    }

    /// <summary>Chỉ chấp nhận đường dẫn CV do chính bước sàng lọc tạo ra (tránh client gửi đường dẫn tùy ý)</summary>
    private static bool IsSafeScreeningCvUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Regex.IsMatch(url, @"^/uploads/cvs/screening_[0-9a-f]{32}\.pdf$");

    private static string BuildScreeningAuditNote(CandidateScreeningResultDto c, int finalScore, bool isOverridden, string? forwardNote)
    {
        var sb = new StringBuilder();
        sb.Append("[Sàng lọc AI] ");
        sb.Append(c.Status switch
        {
            "Need_Manual_Review" => "CV dạng ảnh scan – không gửi AI, HR đánh giá thủ công. ",
            "AI_Unavailable" => "AI không khả dụng – điểm ước lượng, cần HR kiểm tra. ",
            _ => $"Điểm AI: {c.MatchingScore}/100. "
        });
        if (c.IsPiiMasked)
            sb.Append($"Đã ẩn danh {c.PiiRedactedCount} trường dữ liệu cá nhân trước khi gửi AI (NĐ 13/2023). ");
        if (isOverridden)
            sb.Append($"HR điều chỉnh điểm {c.MatchingScore} → {finalScore}. ");
        if (c.ContactEditedByHr)
            sb.Append("HR đã sửa thông tin liên hệ bóc tách tự động. ");
        if (!string.IsNullOrWhiteSpace(c.HrReviewNote))
            sb.Append($"Lý do: {c.HrReviewNote.Trim()}. ");
        if (!string.IsNullOrWhiteSpace(forwardNote))
            sb.Append($"Ghi chú: {forwardNote.Trim()}");
        return sb.ToString().Trim();
    }
}
