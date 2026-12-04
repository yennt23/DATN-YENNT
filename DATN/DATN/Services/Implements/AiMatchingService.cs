using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig;
using DATN.DTOs.Ai;
using DATN.Services.Interfaces;

namespace DATN.Services.Implements;

public class AiMatchingService : IAiMatchingService
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AiMatchingService> _logger;
    private readonly DATN.Data.DATNContext _dbContext;
    private readonly IGeminiApiKeyProvider _apiKeyProvider;

    public AiMatchingService(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<AiMatchingService> logger,
        DATN.Data.DATNContext dbContext,
        IGeminiApiKeyProvider apiKeyProvider)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
        _dbContext = dbContext;
        _apiKeyProvider = apiKeyProvider;
    }

    /// <summary>
    /// Đọc text từ file PDF sử dụng PdfPig
    /// </summary>
    public async Task<string> ExtractTextFromPdfAsync(string filePath)
    {
        try
        {
            _logger.LogInformation("Extracting text from PDF: {FilePath}", filePath);

            if (!System.IO.File.Exists(filePath))
            {
                throw new FileNotFoundException($"PDF file not found: {filePath}");
            }

            var textBuilder = new StringBuilder();

            // Đọc PDF sử dụng PdfPig
            using (var document = PdfDocument.Open(filePath))
            {
                foreach (var page in document.GetPages())
                {
                    var pageText = page.Text;
                    textBuilder.AppendLine(pageText);
                }
            }

            var extractedText = textBuilder.ToString();
            _logger.LogInformation("Extracted {Length} characters from PDF", extractedText.Length);

            return await Task.FromResult(extractedText);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error extracting text from PDF: {FilePath}", filePath);
            throw;
        }
    }

    /// <summary>
    /// Chấm điểm CV bằng Google Gemini AI theo khuôn Rubric ATS chuẩn hóa.
    /// Bảo vệ dữ liệu cá nhân (NĐ 13/2023): chỉ gửi VĂN BẢN CV đã ẩn danh, không gửi file PDF gốc.
    /// </summary>
    public async Task<AiScoreResult> ScoreApplicationAsync(string cvFilePath, string jobDescription, string recruitmentTrack = "PROFESSIONAL", IEnumerable<string?>? knownNames = null)
    {
        try
        {
            _logger.LogInformation("Scoring application with anonymized CV text for file: {FilePath}, Track: {Track}", cvFilePath, recruitmentTrack);

            // Kiểm tra file
            if (!System.IO.File.Exists(cvFilePath))
            {
                throw new FileNotFoundException($"PDF file not found: {cvFilePath}");
            }

            // Lấy API key từ provider
            var apiKey = _apiKeyProvider.GetApiKey("CV");
            if (string.IsNullOrEmpty(apiKey))
            {
                throw new InvalidOperationException("Gemini API key not configured");
            }

            // Trích văn bản CV trên máy chủ rồi ẩn danh hóa trước khi gửi AI
            byte[] fileBytes = await System.IO.File.ReadAllBytesAsync(cvFilePath);
            var cvText = DATN.Helpers.PiiMaskingHelper.ExtractPdfText(fileBytes);
            if (cvText.Trim().Length < DATN.Helpers.PiiMaskingHelper.MinReadableTextLength)
            {
                // PDF scan dạng ảnh: không ẩn danh được nên không gửi cho AI
                throw new InvalidOperationException("CV là file PDF dạng ảnh scan, không trích xuất được văn bản để ẩn danh dữ liệu cá nhân nên không gửi cho AI. Vui lòng đánh giá thủ công.");
            }

            var masked = DATN.Helpers.PiiMaskingHelper.MaskForAi(cvText, knownNames);
            if (!masked.IsSafeForAi)
            {
                // Tự kiểm tra sau khi che vẫn còn dữ liệu cá nhân → không gửi AI
                throw new InvalidOperationException("Sau khi ẩn danh vẫn phát hiện dữ liệu cá nhân (" + string.Join(", ", masked.ResidualIssues) + ") nên không gửi CV cho AI. Vui lòng đánh giá thủ công.");
            }
            var maskedText = masked.MaskedText.Length > 15000 ? masked.MaskedText[..15000] : masked.MaskedText;
            _logger.LogInformation("PII masking: redacted {Count} personal fields before calling AI", masked.RedactedCount);

            // Tạo prompt cho AI theo khuôn ma trận tiêu chí chuẩn ATS
            var prompt = CreateScoringPrompt(jobDescription, recruitmentTrack, maskedText);

            var requestBody = new
            {
                contents = new[]
                {
                    new
                    {
                        role = "user",
                        parts = new object[]
                        {
                            new { text = prompt }
                        }
                    }
                }
            };

            // Gọi Gemini API với cơ chế tự động Fallback Model và báo cáo tình trạng Key
            var responseContent = await PostGeminiContentAsync(apiKey, requestBody);
            _logger.LogDebug("Gemini API response: {Response}", responseContent);

            // Parse response
            var aiResult = ParseGeminiResponse(responseContent);

            _logger.LogInformation("AI scoring completed. Score: {Score}", aiResult.Score);
            return aiResult;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error scoring application with AI Document Native");
            throw;
        }
    }

    /// <summary>
    /// Tạo prompt cho AI theo khuôn ma trận tiêu chuẩn tuyển dụng (Evaluation Framework / Rubric Matrix)
    /// </summary>
    private string CreateScoringPrompt(string jobDescription, string recruitmentTrack, string maskedCvText)
    {
        return $@"Bạn là Hệ thống Trí tuệ Nhân tạo Đánh giá Ứng viên ATS chuyên nghiệp.
Nhiệm vụ của bạn là đọc và phân tích NỘI DUNG CV (đã ẩn danh) của ứng viên, đối chiếu khắt khe và công tâm với Yêu Cầu Tuyển Dụng dưới đây:

**THÔNG TIN CÔNG VIỆC CẦN TUYỂN:**
{jobDescription}

**LUỒNG TUYỂN DỤNG:** {recruitmentTrack}

**QUY TẮC BẢO VỆ DỮ LIỆU CÁ NHÂN (Nghị định 13/2023/NĐ-CP) - BẮT BUỘC:**
- CV đã được che thông tin định danh, hiển thị dạng nhãn [REDACTED_...]. KHÔNG suy đoán hay khôi phục các thông tin này.
- KHÔNG đánh giá, KHÔNG nhắc đến họ tên, giới tính, tuổi, quê quán, tình trạng hôn nhân, tôn giáo, dân tộc của ứng viên.

**NỘI DUNG CV (ĐÃ ẨN DANH):**
""""""
{maskedCvText}
""""""

---
### KHUÔN MA TRẬN ĐÁNH GIÁ CHUẨN ATS (EVALUATION RUBRIC MATRIX):
Hãy đọc kỹ nội dung CV đã ẩn danh ở trên và đánh giá CV theo đúng khuôn 4 tiêu chí (thang điểm 0 - 100):

1. **Khớp Kỹ Năng Chuyên Môn / Kỹ Thuật (technicalSkills - Trọng số 40%):**
   - Đánh giá: Mức độ tương thích giữa công nghệ, thiết bị, kỹ năng thực tế trong CV với các yêu cầu kỹ thuật bắt buộc của công việc.
   - **QUY TẮC RÀO CẢN BẮT BUỘC (CRUCIAL BARRIER RULE):**
     + NẾU CV thuộc chuyên ngành hoặc lĩnh vực hoàn toàn khác biệt với công việc (Ví dụ: Công việc tuyển Kỹ sư Tự động hóa PLC/Điện tử/Cơ điện tử nhưng CV là Lập trình viên Web/Phần mềm C#/Angular; hoặc ngược lại tuyển Lập trình viên mà CV là Kế toán/Hành chính) thì technicalSkills BẮT BUỘC <= 15 điểm.
     + Nếu CV chỉ có kỹ năng cơ bản hoặc phụ trợ: 30 - 50 điểm.
     + Nếu CV đáp ứng được các kỹ năng trọng yếu: 70 - 85 điểm.
     + Nếu chuyên gia xuất sắc, bao quát toàn bộ yêu cầu: 86 - 100 điểm.

2. **Kinh Nghiệm Thực Tế & Dự Án Liên Quan (experience - Trọng số 35%):**
   - Đánh giá: Số năm làm việc, quy mô dự án và môi trường làm việc trước đây so với vị trí cần tuyển.
   - **QUY TẮC RÀO CẢN:**
     + NẾU CV chưa từng làm dự án hay công việc nào liên quan đến lĩnh vực của vị trí tuyển dụng: experience BẮT BUỘC <= 15 điểm.
     + Có kinh nghiệm tương tự nhưng khác môi trường: 40 - 60 điểm.
     + Đúng ngành nghề, đúng vị trí từ 2 năm trở lên: 70 - 90 điểm.

3. **Học Vấn & Bằng Cấp Chuyên Ngành (education - Trọng số 15%):**
   - Đánh giá: Bằng cấp, ngành học tại trường có phù hợp với vị trí công việc.
   - Ngành học không liên quan hoặc trái ngành: 30 - 50 điểm.
   - Đúng chuyên ngành kỹ thuật theo yêu cầu: 75 - 100 điểm.

4. **Kỹ Năng Mềm & Kỹ Năng Bổ Trợ (softSkills - Trọng số 10%):**
   - Đánh giá: Ngoại ngữ, tác phong, tinh thần trách nhiệm, khả năng làm việc nhóm/giải quyết vấn đề. (Thang 40 - 90 điểm).

---
### CÔNG THỨC TÍNH ĐIỂM TỔNG THEO KHUÔN (OVERALL SCORE FORMULA):
`calculatedScore = Round(technicalSkills * 0.40 + experience * 0.35 + education * 0.15 + softSkills * 0.10)`

**ĐIỀU KIỆN CHỐT CHẶN (VETO RULE):**
- NẾU `technicalSkills <= 20` HOẶC `experience <= 20` (Trái ngành / Không có kỹ năng cốt lõi), thì `score` TUYỆT ĐỐI KHÔNG ĐƯỢC VƯỢT QUÁ 30 điểm (Đánh giá Không phù hợp).
- Ngược lại, `score` phải là giá trị làm tròn của `calculatedScore`.

---
### KHUÔN NHẬN XÉT ĐÁNH GIÁ (EXPLANATION FORMAT):
Phần nhận xét `explanation` PHẢI viết theo khuôn mẫu 3 ý rõ ràng, súc tích (tiếng Việt có dấu):
- Điểm phù hợp: [Nêu các điểm khớp nếu có, hoặc ghi rõ: ""Không có kỹ năng chuyên môn phù hợp""]
- Khoảng cách kỹ năng & kinh nghiệm: [Liệt kê cụ thể công nghệ/kỹ năng/kinh nghiệm CV đang thiếu so với JD]
- Kết luận: [Đạt tiêu chuẩn / Cần phỏng vấn thêm / Không phù hợp do trái ngành]

---
### ĐỊNH DẠNG ĐẦU RA JSON (CHỈ TRẢ VỀ JSON THUẦN, KHÔNG THÊM MARKDOWN):
{{
  ""score"": <số nguyên 0-100 tính theo khuôn trên>,
  ""breakdown"": {{
    ""technicalSkills"": <số nguyên 0-100>,
    ""experience"": <số nguyên 0-100>,
    ""education"": <số nguyên 0-100>,
    ""softSkills"": <số nguyên 0-100>
  }},
  ""explanation"": ""<Nhận xét chuẩn theo khuôn 3 ý trên>"",
  ""matchedSkills"": [""<kỹ năng khớp 1>"", ...],
  ""missingSkills"": [""<kỹ năng còn thiếu 1>"", ...]
}}
Lưu ý: CHỈ TRẢ VỀ JSON THUẦN, KHÔNG DÙNG CÚ PHÁP MARKDOWN CODE BLOCK.";
    }

    /// <summary>
    /// Parse response từ Gemini API
    /// </summary>
    private AiScoreResult ParseGeminiResponse(string responseJson)
    {
        try
        {
            using var document = JsonDocument.Parse(responseJson);
            var root = document.RootElement;

            // Lấy text từ response
            var candidates = root.GetProperty("candidates");
            var firstCandidate = candidates[0];
            var content = firstCandidate.GetProperty("content");
            var parts = content.GetProperty("parts");
            var text = parts[0].GetProperty("text").GetString() ?? "";

            _logger.LogDebug("AI generated text: {Text}", text);

            // Clean text (remove markdown code blocks if any)
            text = text.Trim();
            if (text.StartsWith("```json"))
            {
                text = text.Substring(7);
            }
            if (text.StartsWith("```"))
            {
                text = text.Substring(3);
            }
            if (text.EndsWith("```"))
            {
                text = text.Substring(0, text.Length - 3);
            }
            text = text.Trim();

            // Parse JSON result
            using var resultDoc = JsonDocument.Parse(text);
            var resultRoot = resultDoc.RootElement;

            var result = new AiScoreResult
            {
                Score = resultRoot.GetProperty("score").GetInt32(),
                Explanation = resultRoot.GetProperty("explanation").GetString() ?? "",
                MatchedSkills = new List<string>(),
                MissingSkills = new List<string>()
            };

            // Parse breakdown (Explainable AI)
            if (resultRoot.TryGetProperty("breakdown", out var bd))
            {
                var ts = bd.TryGetProperty("technicalSkills", out var pTs) ? pTs.GetInt32() : 0;
                var exVal = bd.TryGetProperty("experience", out var pEx) ? pEx.GetInt32() : 0;
                var ed = bd.TryGetProperty("education", out var pEd) ? pEd.GetInt32() : 0;
                var ss = bd.TryGetProperty("softSkills", out var pSs) ? pSs.GetInt32() : 0;

                result.Breakdown = new DATN.DTOs.Ai.AiScoreBreakdown
                {
                    TechnicalSkills = Math.Clamp(ts, 0, 100),
                    Experience      = Math.Clamp(exVal, 0, 100),
                    Education       = Math.Clamp(ed, 0, 100),
                    SoftSkills      = Math.Clamp(ss, 0, 100),
                };

                // Tính toán điểm tổng theo KHUÔN MA TRẬN CHUẨN ATS (Đảm bảo minh bạch 100%, không bị sai lệch)
                int rubricScore = (int)Math.Round((result.Breakdown.TechnicalSkills * 0.40) + 
                                                  (result.Breakdown.Experience * 0.35) + 
                                                  (result.Breakdown.Education * 0.15) + 
                                                  (result.Breakdown.SoftSkills * 0.10));

                // Quy tắc rào cản Veto: Nếu Kỹ năng hoặc Kinh nghiệm hoàn toàn không khớp (<= 20) -> Tối đa 30 điểm
                if (result.Breakdown.TechnicalSkills <= 20 || result.Breakdown.Experience <= 20)
                {
                    rubricScore = Math.Min(rubricScore, 30);
                }

                result.Score = Math.Clamp(rubricScore, 0, 100);
            }
            else
            {
                // Validate score range nếu không có breakdown
                result.Score = Math.Clamp(result.Score, 0, 100);
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error parsing Gemini response: {Response}", responseJson);
            throw new InvalidOperationException("Failed to parse AI response", ex);
        }
    }

    /// <summary>
    /// Tạo nội dung email bằng AI dựa trên trạng thái ứng tuyển
    /// </summary>
    public async Task<string> GenerateEmailContentAsync(string candidateName, string jobTitle, string status, string companyName)
    {
        try
        {
            _logger.LogInformation("📝 Generating email content for candidate: {CandidateName}, Status: {Status}", candidateName, status);

            var apiKey = _apiKeyProvider.GetApiKey("Email");
            if (string.IsNullOrEmpty(apiKey))
            {
                throw new InvalidOperationException("Gemini API key not configured");
            }

            // ✅ Thêm timestamp để force Gemini không cache
            var timestamp = DateTime.UtcNow.Ticks;

            // Tạo prompt dựa trên status
            string prompt;
            if (status == "HIRED")
            {
                prompt = $@"[Request ID: {timestamp}]

Viết một email chúc mừng ứng viên {candidateName} đã trúng tuyển vị trí {jobTitle} tại công ty {companyName}.

Yêu cầu:
- Văn phong chuyên nghiệp, hào hứng, nhiệt tình
- Chúc mừng ứng viên vì đã thể hiện xuất sắc
- Thông báo sẽ liên hệ sớm để hướng dẫn thủ tục tiếp theo
- Yêu cầu xác nhận phản hồi trong vòng 48 giờ
- Độ dài khoảng 150-200 từ
- Chỉ trả về nội dung Body của email dạng HTML đơn giản (dùng thẻ <p>, <strong>, <br>)
- KHÔNG bao gồm thẻ <html>, <head>, <body> bên ngoài
- KHÔNG thêm markdown code blocks";
            }
            else // REJECTED
            {
                prompt = $@"[Request ID: {timestamp}]

Viết một email từ chối lịch sự gửi đến ứng viên {candidateName} cho vị trí {jobTitle} tại công ty {companyName}.

Yêu cầu:
- Văn phong lịch sự, tinh tế, tôn trọng
- Cảm ơn ứng viên đã quan tâm và dành thời gian ứng tuyển
- Thông báo nhẹ nhàng rằng hồ sơ chưa phù hợp với vị trí lần này
- Khích lệ ứng viên tiếp tục theo dõi các cơ hội khác
- Giữ mối quan hệ tốt đẹp cho tương lai
- Độ dài khoảng 120-150 từ
- Chỉ trả về nội dung Body của email dạng HTML đơn giản (dùng thẻ <p>, <strong>, <br>)
- KHÔNG bao gồm thẻ <html>, <head>, <body> bên ngoài
- KHÔNG thêm markdown code blocks";
            }

            // Tạo request body cho Gemini API
            var requestBody = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = new[]
                        {
                            new { text = prompt }
                        }
                    }
                }
            };

            var responseContent = await PostGeminiContentAsync(apiKey, requestBody);
            
            // Parse response để lấy text
            using var document = System.Text.Json.JsonDocument.Parse(responseContent);
            var root = document.RootElement;
            var candidates = root.GetProperty("candidates");
            var firstCandidate = candidates[0];
            var contentProp = firstCandidate.GetProperty("content");
            var parts = contentProp.GetProperty("parts");
            var emailBody = parts[0].GetProperty("text").GetString() ?? "";

            // Clean up markdown nếu có
            emailBody = emailBody.Trim();
            if (emailBody.StartsWith("```html"))
            {
                emailBody = emailBody.Substring(7);
            }
            if (emailBody.StartsWith("```"))
            {
                emailBody = emailBody.Substring(3);
            }
            if (emailBody.EndsWith("```"))
            {
                emailBody = emailBody.Substring(0, emailBody.Length - 3);
            }
            emailBody = emailBody.Trim();

            _logger.LogInformation("✅ Generated email content successfully");
            return emailBody;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating email content");
            
            // Fallback content nếu AI fail
            if (status == "HIRED")
            {
                return $@"<p>Kính gửi <strong>{candidateName}</strong>,</p>
<p>Chúc mừng bạn! Chúng tôi vui mừng thông báo bạn đã trúng tuyển vị trí <strong>{jobTitle}</strong> tại <strong>{companyName}</strong>.</p>
<p>Chúng tôi sẽ liên hệ với bạn trong thời gian sớm nhất để hướng dẫn các bước tiếp theo.</p>
<p>Trân trọng,<br/>{companyName}</p>";
            }
            else
            {
                return $@"<p>Kính gửi <strong>{candidateName}</strong>,</p>
<p>Cảm ơn bạn đã quan tâm và dành thời gian ứng tuyển vị trí <strong>{jobTitle}</strong> tại <strong>{companyName}</strong>.</p>
<p>Sau khi xem xét kỹ lưỡng, chúng tôi nhận thấy hồ sơ của bạn chưa phù hợp với vị trí này vào thời điểm hiện tại.</p>
<p>Chúng tôi khuyến khích bạn tiếp tục theo dõi các cơ hội khác tại công ty.</p>
<p>Trân trọng,<br/>{companyName}</p>";
            }
        }
    }

    /// <summary>
    /// Sinh đoạn mở đầu cho email mời phỏng vấn (Human-in-the-loop)
    /// </summary>
    public async Task<string> GenerateInterviewOpeningAsync(Guid candidateId, Guid jobId)
    {
        try
        {
            _logger.LogInformation("📝 Sinh đoạn mở đầu email mời phỏng vấn cho CandidateId: {CandidateId}, JobId: {JobId}", candidateId, jobId);

            // Ưu tiên dữ liệu snapshot theo application để lấy đúng tên ứng viên đã nhập khi apply.
            var latestApplication = await _dbContext.Applications
                .Where(a => a.CandidateId == candidateId && a.JobId == jobId)
                .OrderByDescending(a => a.AppliedAt)
                .Select(a => new
                {
                    a.ContactName,
                    a.CandidateId,
                    a.JobId
                })
                .FirstOrDefaultAsync();

            // Lấy thông tin ứng viên
            var candidate = await _dbContext.Candidates
                .Include(c => c.CandidateSkills)
                    .ThenInclude(cs => cs.Skill)
                .Include(c => c.CandidateExperiences)
                .FirstOrDefaultAsync(c => c.CandidateId == candidateId && !c.IsDeleted);

            if (candidate == null)
            {
                throw new InvalidOperationException($"Không tìm thấy ứng viên với ID: {candidateId}");
            }

            // Lấy thông tin Job
            var job = await _dbContext.Jobs
                .FirstOrDefaultAsync(j => j.JobId == jobId && !j.IsDeleted);

            if (job == null)
            {
                throw new InvalidOperationException($"Không tìm thấy công việc với ID: {jobId}");
            }

            var displayName = latestApplication?.ContactName?.Trim();
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = candidate.FullName;
            }

            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = "ứng viên";
            }

            // Tạo thông tin điểm mạnh từ kỹ năng và kinh nghiệm
            var skills = candidate.CandidateSkills?.Select(cs => cs.Skill?.Name).Where(s => !string.IsNullOrEmpty(s)).ToList() ?? new List<string>();
            var experiences = candidate.CandidateExperiences?.Select(e => $"{e.Title} tại {e.Company}").ToList() ?? new List<string>();

            var apiKey = _apiKeyProvider.GetApiKey("Email");
            if (string.IsNullOrEmpty(apiKey))
            {
                throw new InvalidOperationException("Gemini API key chưa được cấu hình");
            }

            // Tạo prompt theo yêu cầu
            var prompt = $@"Dựa trên hồ sơ ứng viên {displayName}, hãy viết một đoạn mở đầu email mời phỏng vấn thật ấn tượng.

Thông tin ứng viên:
- Tên: {displayName}
- Kỹ năng: {(skills.Any() ? string.Join(", ", skills) : "Chưa cập nhật")}
- Kinh nghiệm: {(experiences.Any() ? string.Join("; ", experiences) : "Chưa cập nhật")}
- Headline: {candidate.Headline ?? "Chưa cập nhật"}

Vị trí ứng tuyển: {job.Title}
Mô tả công việc: {job.Description ?? ""}
Yêu cầu: {job.Requirements ?? ""}

Khen ngợi điểm mạnh cụ thể của họ liên quan đến Job {job.Title}.
Giọng văn: Chuyên nghiệp, hào hứng, cá nhân hóa.
Chỉ trả về đoạn văn đó (2-3 câu), không viết tiêu đề hay kết bài, không thêm markdown.";

            // Gọi Gemini API
            var requestBody = new
            {
                contents = new[]
                {
                    new { parts = new[] { new { text = prompt } } }
                }
            };

            var responseContent = await PostGeminiContentAsync(apiKey, requestBody);
            
            // Parse response
            using var document = JsonDocument.Parse(responseContent);
            var root = document.RootElement;
            var candidates = root.GetProperty("candidates");
            var firstCandidate = candidates[0];
            var contentProp = firstCandidate.GetProperty("content");
            var parts = contentProp.GetProperty("parts");
            var openingText = parts[0].GetProperty("text").GetString() ?? "";

            // Clean up
            openingText = openingText.Trim();

            _logger.LogInformation("✅ Đã sinh đoạn mở đầu email thành công");
            return openingText;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi sinh đoạn mở đầu email");
            
            // Fallback content
            var fallbackApplication = await _dbContext.Applications
                .Where(a => a.CandidateId == candidateId && a.JobId == jobId)
                .OrderByDescending(a => a.AppliedAt)
                .Select(a => new { a.ContactName })
                .FirstOrDefaultAsync();
            var candidate = await _dbContext.Candidates.FindAsync(candidateId);
            var job = await _dbContext.Jobs.FindAsync(jobId);
            var fallbackName = fallbackApplication?.ContactName?.Trim();
            if (string.IsNullOrWhiteSpace(fallbackName))
            {
                fallbackName = candidate?.FullName;
            }

            return $"Chào {fallbackName ?? "bạn"}, chúng tôi rất ấn tượng với hồ sơ của bạn và muốn mời bạn tham gia phỏng vấn cho vị trí {job?.Title ?? "công việc"}.";
        }
    }

    /// <summary>
    /// Sinh toàn bộ nội dung email từ chối (Human-in-the-loop)
    /// </summary>
    public async Task<string> GenerateRejectionEmailAsync(string candidateName, string jobTitle, List<string> reasons, string note)
    {
        try
        {
            _logger.LogInformation("📝 Sinh email từ chối cho ứng viên: {CandidateName}, Vị trí: {JobTitle}", candidateName, jobTitle);

            var apiKey = _apiKeyProvider.GetApiKey("Email");
            if (string.IsNullOrEmpty(apiKey))
            {
                throw new InvalidOperationException("Gemini API key chưa được cấu hình");
            }

            var reasonsText = reasons != null && reasons.Any() 
                ? string.Join(", ", reasons) 
                : "Hồ sơ chưa phù hợp với yêu cầu hiện tại";

            // Tạo prompt theo yêu cầu
            var prompt = $@"Viết email từ chối ứng viên {candidateName} cho vị trí {jobTitle}.

Lý do từ chối: {reasonsText}
Ghi chú thêm từ HR: {(string.IsNullOrEmpty(note) ? "Không có ghi chú thêm" : note)}

Giọng văn: Lịch sự, tiếc nuối, động viên họ ứng tuyển lần sau.
Tuyệt đối không quá gay gắt.

Trả về nội dung email dạng HTML đơn giản (dùng thẻ <p>, <strong>, <br>).
KHÔNG bao gồm thẻ <html>, <head>, <body> bên ngoài.
KHÔNG thêm markdown code blocks.
Độ dài: 150-200 từ.";

            // Gọi Gemini API
            var requestBody = new
            {
                contents = new[]
                {
                    new { parts = new[] { new { text = prompt } } }
                }
            };

            var responseContent = await PostGeminiContentAsync(apiKey, requestBody);
            
            // Parse response
            using var document = JsonDocument.Parse(responseContent);
            var root = document.RootElement;
            var candidates = root.GetProperty("candidates");
            var firstCandidate = candidates[0];
            var contentProp = firstCandidate.GetProperty("content");
            var parts = contentProp.GetProperty("parts");
            var emailBody = parts[0].GetProperty("text").GetString() ?? "";

            // Clean up markdown nếu có
            emailBody = emailBody.Trim();
            if (emailBody.StartsWith("```html"))
            {
                emailBody = emailBody.Substring(7);
            }
            if (emailBody.StartsWith("```"))
            {
                emailBody = emailBody.Substring(3);
            }
            if (emailBody.EndsWith("```"))
            {
                emailBody = emailBody.Substring(0, emailBody.Length - 3);
            }
            emailBody = emailBody.Trim();

            _logger.LogInformation("✅ Đã sinh email từ chối thành công");
            return emailBody;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi sinh email từ chối");
            
            // Fallback content
            return $@"<p>Kính gửi <strong>{candidateName}</strong>,</p>
<p>Cảm ơn bạn đã quan tâm và dành thời gian ứng tuyển vị trí <strong>{jobTitle}</strong>.</p>
<p>Sau khi xem xét kỹ lưỡng, chúng tôi rất tiếc phải thông báo rằng hồ sơ của bạn chưa phù hợp với vị trí này vào thời điểm hiện tại.</p>
<p>Chúng tôi trân trọng sự quan tâm của bạn và khuyến khích bạn tiếp tục theo dõi các cơ hội khác phù hợp hơn trong tương lai.</p>
<p>Chúc bạn nhiều thành công!</p>
<p>Trân trọng,<br/>Phòng Nhân sự</p>";
        }
    }

    /// <summary>
    /// Đánh giá câu trả lời của ứng viên trong phỏng vấn bằng AI (Tech Lead Judge)
    /// </summary>
    public async Task<string> EvaluateAnswerAsync(string question, string candidateAnswer)
    {
        try
        {
            _logger.LogInformation(" Đánh giá câu trả lời bằng AI cho câu hỏi: {Question}", question);

            var apiKey = _apiKeyProvider.GetNextApiKey();
            if (string.IsNullOrEmpty(apiKey))
            {
                throw new InvalidOperationException("Gemini API key chưa được cấu hình");
            }

            // Tạo prompt theo yêu cầu
            var prompt = $@"Bạn là chuyên gia tuyển dụng Tech Lead. Với câu hỏi: ""{question}"" và câu trả lời tóm tắt của ứng viên: ""{candidateAnswer}"", hãy:

1. Đánh giá độ chính xác (thang 10).
2. Chỉ ra điểm thiếu sót/sai lầm (ngắn gọn dưới 3 dòng).

Trả về kết quả dưới dạng JSON với cấu trúc sau (KHÔNG thêm markdown, chỉ trả về JSON thuần):
{{
  ""score"": <số từ 1-10>,
  ""assessment"": ""<nhận xét ngắn gọn dưới 3 dòng>""
}}";

            // Gọi Gemini API
            var requestBody = new
            {
                contents = new[]
                {
                    new { parts = new[] { new { text = prompt } } }
                }
            };

            var responseContent = await PostGeminiContentAsync(apiKey, requestBody);
            
            // Parse response
            using var document = JsonDocument.Parse(responseContent);
            var root = document.RootElement;
            var candidates = root.GetProperty("candidates");
            var firstCandidate = candidates[0];
            var contentProp = firstCandidate.GetProperty("content");
            var parts = contentProp.GetProperty("parts");
            var resultText = parts[0].GetProperty("text").GetString() ?? "";

            // Clean up markdown nếu có
            resultText = resultText.Trim();
            if (resultText.StartsWith("```json"))
            {
                resultText = resultText.Substring(7);
            }
            if (resultText.StartsWith("```"))
            {
                resultText = resultText.Substring(3);
            }
            if (resultText.EndsWith("```"))
            {
                resultText = resultText.Substring(0, resultText.Length - 3);
            }
            resultText = resultText.Trim();

            _logger.LogInformation("✅ Đã đánh giá câu trả lời thành công");
            return resultText;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi đánh giá câu trả lời");
            
            // Fallback content
            return @"{
  ""score"": 5,
  ""assessment"": ""Không thể đánh giá câu trả lời do lỗi hệ thống. Vui lòng thử lại sau.""
}";
        }
    }

    private async Task<string> PostGeminiContentAsync(string apiKey, object requestBody)
    {
        var jsonContent = JsonSerializer.Serialize(requestBody);
        var modelsToTry = new[] { "gemini-2.5-flash", "gemini-3-flash-preview", "gemini-2.5-flash-lite", "gemini-2.0-flash" };
        HttpResponseMessage? response = null;
        string? lastError = null;

        // Thử tối đa 3 API key khác nhau nếu key hiện tại gặp lỗi 429 / 400 / 403
        var currentKey = apiKey;
        for (int keyAttempt = 0; keyAttempt < 3; keyAttempt++)
        {
            if (keyAttempt > 0)
            {
                try
                {
                    currentKey = _apiKeyProvider.GetNextApiKey();
                }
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
                        _apiKeyProvider.ReportSuccess(currentKey);
                        return await response.Content.ReadAsStringAsync();
                    }

                    lastError = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("Gemini API call with model {Model} (keyAttempt={KeyAttempt}) failed: {StatusCode} - {Error}", model, keyAttempt + 1, response.StatusCode, lastError);
                    if (response.StatusCode == System.Net.HttpStatusCode.BadRequest ||
                        response.StatusCode == System.Net.HttpStatusCode.Forbidden ||
                        (int)response.StatusCode == 429)
                    {
                        _apiKeyProvider.ReportFailure(currentKey, lastError);
                        break; // Chuyển sang key tiếp theo ở vòng lặp ngoài
                    }
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    _logger.LogWarning(ex, "Lỗi gọi model {Model}", model);
                }
            }
        }

        _apiKeyProvider.ReportFailure(currentKey, lastError);
        throw new HttpRequestException($"Gemini API error: {response?.StatusCode} - {lastError}");
    }
}

