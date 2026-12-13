using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Diagnostics;
using DATN.Models;
using DATN.Data;
using DATN.Entities;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using DATN.Services.Interfaces;
using DATN.Services.Implements;

namespace DATN.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ChatbotController : ControllerBase
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<ChatbotController> _logger;
        private readonly IConfiguration _configuration;
        private readonly DATNContext _context;
        private readonly IMemoryCache _cache;
        private readonly IGeminiApiKeyProvider _apiKeyProvider;
        private readonly IntentClassifier _intentClassifier;
        private readonly EntityExtractor _entityExtractor;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly DATN.Services.Background.IBackgroundTaskQueue _taskQueue;

        public ChatbotController(
            IHttpClientFactory httpClientFactory, 
            ILogger<ChatbotController> logger, 
            IConfiguration configuration,
            DATNContext context,
            IMemoryCache cache,
            IGeminiApiKeyProvider apiKeyProvider,
            IntentClassifier intentClassifier,
            EntityExtractor entityExtractor,
            IServiceScopeFactory scopeFactory,
            DATN.Services.Background.IBackgroundTaskQueue taskQueue)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _configuration = configuration;
            _context = context;
            _cache = cache;
            _apiKeyProvider = apiKeyProvider;
            _intentClassifier = intentClassifier;
            _entityExtractor = entityExtractor;
            _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
            _taskQueue = taskQueue ?? throw new ArgumentNullException(nameof(taskQueue));
        }

        [HttpGet("admin/faqs")]
        [Authorize(Roles = "ADMIN,HR")]
        public async Task<IActionResult> GetFaqs([FromQuery] string? search = null, [FromQuery] bool? isActive = null)
        {
            var query = _context.ChatbotFaqs.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(search))
            {
                var keyword = search.Trim().ToLower();
                query = query.Where(x => x.Question.ToLower().Contains(keyword)
                    || x.Answer.ToLower().Contains(keyword)
                    || (x.Keywords != null && x.Keywords.ToLower().Contains(keyword))
                    || x.Category.ToLower().Contains(keyword));
            }

            if (isActive.HasValue)
            {
                query = query.Where(x => x.IsActive == isActive.Value);
            }

            var items = await query
                .OrderByDescending(x => x.IsActive)
                .ThenByDescending(x => x.Priority)
                .ThenBy(x => x.Question)
                .Select(x => new ChatbotFaqAdminDto
                {
                    FaqId = x.FaqId,
                    Question = x.Question,
                    Answer = x.Answer,
                    Category = x.Category,
                    Keywords = x.Keywords,
                    Priority = x.Priority,
                    IsActive = x.IsActive,
                    CreatedAt = x.CreatedAt,
                    UpdatedAt = x.UpdatedAt
                })
                .ToListAsync();

            return Ok(items);
        }

        [HttpPost("admin/faqs")]
        [Authorize(Roles = "ADMIN,HR")]
        public async Task<IActionResult> CreateFaq([FromBody] UpsertChatbotFaqDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.Question) || string.IsNullOrWhiteSpace(dto.Answer))
            {
                return BadRequest(new { message = "Question và Answer là bắt buộc." });
            }

            var faq = new ChatbotFaq
            {
                FaqId = Guid.NewGuid(),
                Question = dto.Question.Trim(),
                Answer = dto.Answer.Trim(),
                Category = string.IsNullOrWhiteSpace(dto.Category) ? "General" : dto.Category.Trim(),
                Keywords = NormalizeKeywords(dto.Keywords),
                Priority = dto.Priority,
                IsActive = dto.IsActive,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = GetCurrentUserIdOrNull()
            };

            _context.ChatbotFaqs.Add(faq);
            await _context.SaveChangesAsync();

            return Ok(new { message = "Tạo FAQ thành công.", faqId = faq.FaqId });
        }

        [HttpPut("admin/faqs/{faqId:guid}")]
        [Authorize(Roles = "ADMIN,HR")]
        public async Task<IActionResult> UpdateFaq(Guid faqId, [FromBody] UpsertChatbotFaqDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.Question) || string.IsNullOrWhiteSpace(dto.Answer))
            {
                return BadRequest(new { message = "Question và Answer là bắt buộc." });
            }

            var faq = await _context.ChatbotFaqs.FirstOrDefaultAsync(x => x.FaqId == faqId);
            if (faq == null)
            {
                return NotFound(new { message = "Không tìm thấy FAQ." });
            }

            faq.Question = dto.Question.Trim();
            faq.Answer = dto.Answer.Trim();
            faq.Category = string.IsNullOrWhiteSpace(dto.Category) ? "General" : dto.Category.Trim();
            faq.Keywords = NormalizeKeywords(dto.Keywords);
            faq.Priority = dto.Priority;
            faq.IsActive = dto.IsActive;
            faq.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            return Ok(new { message = "Cập nhật FAQ thành công." });
        }

        [HttpPatch("admin/faqs/{faqId:guid}/toggle")]
        [Authorize(Roles = "ADMIN,HR")]
        public async Task<IActionResult> ToggleFaq(Guid faqId)
        {
            var faq = await _context.ChatbotFaqs.FirstOrDefaultAsync(x => x.FaqId == faqId);
            if (faq == null)
            {
                return NotFound(new { message = "Không tìm thấy FAQ." });
            }

            faq.IsActive = !faq.IsActive;
            faq.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            return Ok(new { message = faq.IsActive ? "Đã bật FAQ." : "Đã tắt FAQ.", isActive = faq.IsActive });
        }

        [HttpDelete("admin/faqs/{faqId:guid}")]
        [Authorize(Roles = "ADMIN,HR")]
        public async Task<IActionResult> DeleteFaq(Guid faqId)
        {
            var faq = await _context.ChatbotFaqs.FirstOrDefaultAsync(x => x.FaqId == faqId);
            if (faq == null)
            {
                return NotFound(new { message = "Không tìm thấy FAQ." });
            }

            _context.ChatbotFaqs.Remove(faq);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Đã xóa FAQ." });
        }

        [HttpPost("ask")]
        public async Task Ask([FromBody] ChatRequestDto request)
        {
            if (string.IsNullOrWhiteSpace(request.Message))
            {
                await WriteStreamEvent(Response, "Vui lòng nhập lời nhắn của bạn.");
                return;
            }

            _logger.LogInformation($"[Chatbot] Nhận yêu cầu: {request.Message}");

            try
            {
                // BẮT BUỘC: Đặt Timeout tối đa lên 120s dể phòng trường hợp AI sinh text lên tới 5 trang giấy
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

                // Lớp trả lời nhanh: ưu tiên FAQ trước khi gọi LLM để giảm độ "tù" và giảm token.
                var faqAnswer = await TryGetFaqAnswerAsync(request.Message, cts.Token);
                if (!string.IsNullOrWhiteSpace(faqAnswer))
                {
                    await WriteStreamEvent(Response, faqAnswer);
                    return;
                }

                var sw = Stopwatch.StartNew();
                var httpClient = _httpClientFactory.CreateClient("GeminiClient");

                // Ensure we have a session id and persist the user message
                var sessionId = request.SessionId ?? Guid.NewGuid();
                var savedUserMessage = await SaveUserMessageAsync(request.Message, sessionId, cts.Token);

                var apiKey = _apiKeyProvider.GetApiKey("Chatbot");
                if (string.IsNullOrEmpty(apiKey))
                {
                    _logger.LogWarning("Gemini API Key is not configured.");
                    await WriteStreamEvent(Response, "Lỗi Server: Chưa cấu hình Gemini API Key.");
                    return;
                }

                // 1. Phân luồng dữ liệu (RAG Keyword Router)
                var msgLower = request.Message.ToLower();
                // Nhận diện từ khóa tuyển dụng nhà máy, KCN và kỹ thuật
                var isJobQuery = Regex.IsMatch(msgLower, @"(việc|job|công việc|công nhân|kỹ sư|kỹ thuật|smt|bảo trì|plc|qa|qc|iqc|oqc|kho|thủ kho|lái xe|xe nâng|sản xuất|lao động|phụ kho|lắp ráp|vận hành|cơ khí|điện tử|lập trình|fullstack|tuyển|vị trí|chân chạy|thời vụ|chính thức|thông tin|mô tả|ứng tuyển)");
                var isSkillQuery = Regex.IsMatch(msgLower, @"(kỹ năng|skill|yêu cầu|tiêu chuẩn|bằng cấp|chứng chỉ|tiêu chí|kinh nghiệm)");
                // Nới lỏng Regex: Chấp nhận các câu chào ngắn gọn (dưới 30 ký tự)
                var isSmallTalk = request.Message.Length < 35 && Regex.IsMatch(msgLower, @"^(hi|hello|chào|xin chào|ê|alo|bye|tạm biệt|hi there|hey|tư vấn|bạn là ai|giúp|trợ giúp)");

                string systemPrompt = "";

                if (isSmallTalk)
                {
                    Response.ContentType = "text/event-stream";
                    Response.Headers["Cache-Control"] = "no-cache";
                    Response.Headers["Connection"] = "keep-alive";

                    var greetingMsg = "Chào bạn! Tôi là ATS Assistant - Trợ lý tuyển dụng thông minh của Hệ thống Tuyển dụng KCN & Nhà Máy ATS Industrial. Tôi có thể hỗ trợ bạn tra cứu vị trí việc làm, chế độ lương thưởng, phụ cấp chuyên cần, ca kíp nhà máy, hoặc hướng dẫn hồ sơ tiếp nhận và thử việc 30 ngày. Bạn đang quan tâm đến công việc hoặc xưởng nào?";
                    var words = greetingMsg.Split(' ');
                    foreach (var word in words)
                    {
                        var chunkObj = new { text = word + " " };
                        await Response.WriteAsync($"data: {JsonSerializer.Serialize(chunkObj)}\n\n", cts.Token);
                        await Response.Body.FlushAsync(cts.Token);
                        await Task.Delay(25); 
                    }
                    await Response.WriteAsync("data: [DONE]\n\n", cts.Token);
                    await Response.Body.FlushAsync(cts.Token);
                    return; 
                }
                else
                {
                    systemPrompt = $@"Bạn là ATS Assistant - AI tư vấn tuyển dụng & quản trị nhân sự thông minh của Hệ thống Tuyển dụng KCN ATS Industrial. 
Hôm nay là {DateTime.Now:dd/MM/yyyy HH:mm:ss} (Năm {DateTime.Now.Year}).

=== PERSONA & TONE ===
Bạn là chuyên gia tư vấn tuyển dụng nhà máy & khu công nghiệp thân thiện, thực tế, ân cần và chuyên nghiệp:
• Tư vấn rõ ràng, dễ hiểu cho người lao động, công nhân sản xuất và kỹ sư nhà máy
• Thấu hiểu nhu cầu: thu nhập thực tế, tiền ăn ca, phụ cấp chuyên cần, xe đưa đón, ký túc xá, chế độ BHXH
• Hướng dẫn chi tiết thủ tục hồ sơ (CCCD gắn chip, giấy khám sức khỏe KSK đạt chuẩn KCN, sơ yếu lý lịch)
• Giải thích quy trình tiếp nhận: cấp mã nhân viên, mở tài khoản ngân hàng, 30 ngày thử việc và ký hợp đồng chính thức
• Khích lệ và hỗ trợ ứng viên tự tin tham gia phỏng vấn

=== SCOPE & GUARDRAILS ===
CHỈ ĐƯỢC PHÉP tư vấn về:
✓ Các vị trí việc làm nhà máy: Công nhân SMT, Lắp ráp cơ khí, Kỹ thuật bảo trì PLC, Chuyên viên QA/QC, Kho vận, Lái xe nâng...
✓ Chế độ đãi ngộ: Lương cơ bản, phụ cấp ca kíp, tăng ca OT, tiền ăn, nhà ở ký túc xá, thưởng lễ tết
✓ Quy trình tuyển dụng KCN: Tiếp nhận qua QR Form, phỏng vấn, khám sức khỏe, onboard, thử việc 30 ngày
✓ Nội quy an toàn lao động, phòng sạch, đồng phục và bảo hộ lao động

NẾU người dùng hỏi ngoài phạm vi (chính trị, giải trí không liên quan, code ngẫu nhiên...):
→ TỪ CHỐI LỊCH SỰ: 'Xin lỗi, tôi là trợ lý chuyên trách tuyển dụng của ATS Industrial. Bạn có câu hỏi nào về các vị trí việc làm hoặc chế độ tại các nhà máy KCN không?'

=== NGUYÊN TẮC TRẢ LỜI ===
• Trả lời ngắn gọn, thực tế, đi thẳng vào vấn đề bằng tiếng Việt tự nhiên
• Gạch đầu dòng rõ ràng các quyền lợi, yêu cầu và mức lương cụ thể
• Nhắc nhở người lao động chuẩn bị đầy đủ CCCD và giấy khám sức khỏe khi đi phỏng vấn";
                }

                if (isJobQuery)
                {
                    // Lấy Real-time 5 công việc OPEN mới nhất từ Database để prompt nhẹ và phản hồi nhanh
                    var activeJobs = await GetLatestOpenJobsAsync(5, cts.Token);

                    _logger.LogInformation($"[Chatbot] Đã tìm thấy {activeJobs.Count} jobs KCN mới nhất cho RAG.");

                    var jobsContext = activeJobs.Any()
                        ? "=== 5 CHIẾN DỊCH VIỆC LÀM MỚI NHẤT ĐANG TUYỂN DỤNG TẠI ATS INDUSTRIAL (DỮ LIỆU THẬT TỪ DATABASE) ===\n" + string.Join("\n---\n", activeJobs.Select((j, idx) =>
                        {
                            var salaryText = j.SalaryMin.HasValue || j.SalaryMax.HasValue
                                ? $"{j.SalaryMin?.ToString("N0") ?? "Thỏa thuận"} - {j.SalaryMax?.ToString("N0") ?? "Thỏa thuận"} {j.Currency ?? "VNĐ"}/tháng"
                                : "Thỏa thuận";
                            return $"#{idx + 1}: {j.Title} | Bộ phận: {j.DepartmentName} | Địa điểm: {j.Location} | SL: {j.NumberOfPositions} | Lương: {salaryText}\n" +
                                   $"Mô tả: {(j.Description?.Length > 120 ? j.Description.Substring(0, 120) + "..." : j.Description)}\n" +
                                   $"Yêu cầu: {(j.Requirements?.Length > 120 ? j.Requirements.Substring(0, 120) + "..." : j.Requirements)}";
                        }))
                        : "Hiện tại hệ thống chưa có vị trí nào đang mở tuyển.";

                    systemPrompt += $"\n{jobsContext}\n\nKhi ứng viên hỏi về công việc:\n• CHỈ sử dụng danh sách công việc thật ở trên, KHÔNG bịa thêm vị trí ngoài danh sách\n• Nếu hỏi chi tiết 1 vị trí, nêu rõ bộ phận, địa điểm, số lượng, mức lương, mô tả và yêu cầu của đúng vị trí đó\n• Nếu hỏi chung về công việc đang tuyển, liệt kê gọn 5 vị trí mới nhất ở trên";
                }
                else if (isSkillQuery)
                {
                    // Cache kỹ năng tận 60 phút vì nó hiếm khi thay đổi
                    if (!_cache.TryGetValue("Chatbot_TopSkills", out List<string>? skills) || skills == null)
                    {
                        // Lấy top các kỹ năng chưa bị khóa
                         skills = await _context.Skills
                            .Where(s => !s.IsDeleted)
                            .Take(15)
                            .Select(s => s.Name)
                            .ToListAsync(cts.Token);

                        var cacheEntryOptions = new MemoryCacheEntryOptions()
                             .SetAbsoluteExpiration(TimeSpan.FromMinutes(60));
                         _cache.Set("Chatbot_TopSkills", skills, cacheEntryOptions);
                    }
                    
                    var skillsStr = skills.Any() ? string.Join(", ", skills) : "Chưa cập nhật kỹ năng.";
                    systemPrompt += $"\nDanh sách Công nghệ/Kỹ năng công ty hay dùng:\n{skillsStr}";
                }

                // 2. Chuẩn bị Payload chuẩn Google (Dùng system_instruction để tách rào chắn ra token riêng)
                var contentsList = new List<object>();
                
                // Thêm lịch sử (2 câu gần nhất - đủ để AI hiểu ngữ cảnh mà không gây nặng Quota)
                if (request.History != null && request.History.Any())
                {
                    foreach (var h in request.History.TakeLast(2))
                    {
                        if (string.IsNullOrWhiteSpace(h.Content)) continue;
                        contentsList.Add(new 
                        { 
                            role = h.Role.ToLower() == "bot" ? "model" : "user", 
                            parts = new[] { new { text = h.Content } } 
                        });
                    }
                }

                // Tin nhắn hiện tại (SẠCH HOÀN TOÀN - không có system prompt nhồi vào)
                contentsList.Add(new 
                { 
                    role = "user", 
                    parts = new[] { new { text = request.Message } } 
                });

                // system_instruction: Tách rào chắn thành token riêng (Cách Google khuyến nghị nhất)
                // Cần dùng Dictionary vì C# không cho phép gach_dưới trong anonymous type identifier
                var payloadObj = new Dictionary<string, object>
                {
                    ["system_instruction"] = new { parts = new[] { new { text = systemPrompt } } },
                    ["contents"] = contentsList.ToArray()
                };
                var payloadJson = JsonSerializer.Serialize(payloadObj);

                // 3. Khởi tạo SSE HTTP Headers trước khi gọi Google
                Response.ContentType = "text/event-stream";
                Response.Headers["Cache-Control"] = "no-cache";
                Response.Headers["Connection"] = "keep-alive";
                await Response.Body.FlushAsync(cts.Token);

                // Gửi sessionId về client ngay lập tức để frontend lưu lại (nếu client cần)
                try
                {
                    var sessObj = new { sessionId = sessionId };
                    await Response.WriteAsync($"data: {JsonSerializer.Serialize(sessObj)}\n\n", cts.Token);
                    await Response.Body.FlushAsync(cts.Token);
                }
                catch { }

                // 4. Hàm thực thi HTTP Call hỗ trợ Streaming với retry + per-key reporting
                async Task<HttpResponseMessage> CallGeminiWithRetry(string baseModelUrl, string json, string moduleName)
                {
                    var maxAttempts = 2;
                    var attempt = 0;
                    var delayMs = 400;
                    var modelsToTry = _apiKeyProvider.GetModelsToTry();

                    while (attempt < maxAttempts && !cts.IsCancellationRequested)
                    {
                        attempt++;
                        string key;
                        try
                        {
                            key = attempt == 1 ? _apiKeyProvider.GetApiKey(moduleName) : _apiKeyProvider.GetNextApiKey();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Lỗi khi lấy Gemini API key");
                            throw;
                        }

                        HttpResponseMessage? lastResp = null;
                        foreach (var modelName in modelsToTry)
                        {
                            var urlWithKey = DATN.Services.Implements.GeminiApiKeyProvider.BuildGenerateContentUrl(key, modelName, isStream: true);
                            try
                            {
                                using var perCallCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                                perCallCts.CancelAfter(TimeSpan.FromSeconds(15));

                                var req = new HttpRequestMessage(HttpMethod.Post, urlWithKey)
                                {
                                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                                };

                                _logger.LogInformation("[Gemini] Gọi API model {Model} (attempt {Attempt}) với key {KeyPreview}", modelName, attempt, TruncateKeyForLogs(key));
                                var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, perCallCts.Token);

                                if (resp.IsSuccessStatusCode)
                                {
                                    _apiKeyProvider.ReportSuccess(key);
                                    return resp;
                                }

                                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                                {
                                    _logger.LogWarning("[Gemini] Model {Model} trả 404, chuyển sang model fallback kế tiếp", modelName);
                                    resp.Dispose();
                                    continue;
                                }

                                lastResp = resp;
                                break;
                            }
                            catch (OperationCanceledException) when (cts.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                _apiKeyProvider.ReportFailure(key);
                                _logger.LogWarning(ex, "Lỗi/Timeout khi gọi Gemini model {Model} trên attempt {Attempt}", modelName, attempt);
                                lastResp = null;
                                break;
                            }
                        }

                        if (lastResp != null)
                        {
                            _apiKeyProvider.ReportFailure(key);
                            _logger.LogWarning("[Gemini] Non-success status {Status} on attempt {Attempt} (key preview: {KeyPreview})", lastResp.StatusCode, attempt, TruncateKeyForLogs(key));
                            lastResp.Dispose();
                        }

                        if (attempt < maxAttempts)
                        {
                            await Task.Delay(delayMs, cts.Token);
                            delayMs *= 2;
                        }
                    }

                    throw new HttpRequestException("Failed to call Gemini after multiple attempts");
                }

                var primaryModel = _apiKeyProvider.GetPrimaryModel();
                var baseUrl = $"https://generativelanguage.googleapis.com/v1beta/models/{primaryModel}:streamGenerateContent?alt=sse";
                _logger.LogInformation($"[Gemini AI] Gọi API... Tokens ước tính: {payloadJson.Length} chars.");
                HttpResponseMessage response;
                try
                {
                    response = await CallGeminiWithRetry(baseUrl, payloadJson, "Chatbot");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Gọi Gemini thất bại sau retry, kích hoạt bộ phản hồi thông minh KCN dự phòng từ Database");
                    var smartAnswer = await GenerateSmartFallbackAnswerAsync(request.Message, cts.Token);
                    await WriteStreamEvent(Response, smartAnswer);
                    await SaveAssistantMessageAsync(smartAnswer, sessionId, cts.Token);
                    return;
                }
                // 5. Đọc Stream liên tục và đẩy về luồng Console/Angular
                using var responseStream = await response.Content.ReadAsStreamAsync(cts.Token);
                using var reader = new StreamReader(responseStream);

                var assistantSb = new StringBuilder();

                while (!reader.EndOfStream && !cts.Token.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(cts.Token);
                    if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data: ")) continue;

                    var jsonPayload = line.Substring("data: ".Length).Trim();
                    if (jsonPayload == "[DONE]") break; // Xong phiên chat

                    try 
                    {
                        using var document = JsonDocument.Parse(jsonPayload);
                        var candidates = document.RootElement.GetProperty("candidates");
                        if (candidates.GetArrayLength() > 0)
                        {
                            var contentProp = candidates[0].GetProperty("content");
                            if (contentProp.TryGetProperty("parts", out var parts) && parts.GetArrayLength() > 0)
                            {
                                if (parts[0].TryGetProperty("text", out var textElement))
                                {
                                    var textChunk = textElement.GetString();
                                    if (!string.IsNullOrEmpty(textChunk))
                                    {
                                        assistantSb.Append(textChunk);
                                        var chunkObj = new { text = textChunk };
                                        var chunkJson = JsonSerializer.Serialize(chunkObj);
                                        await Response.WriteAsync($"data: {chunkJson}\n\n", cts.Token);
                                        await Response.Body.FlushAsync(cts.Token);
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning($"Bỏ qua chunk JSON dị dạng từ Gemini: {ex.Message}");
                    }
                }
                
                // Nếu Gemini không trả về nội dung nào (stream rỗng), tự động dùng fallback DB để không treo giao diện
                if (assistantSb.Length == 0)
                {
                    var fallbackAnswer = await GenerateSmartFallbackAnswerAsync(request.Message, cts.Token);
                    assistantSb.Append(fallbackAnswer);
                    var fbJson = JsonSerializer.Serialize(new { text = fallbackAnswer });
                    await Response.WriteAsync($"data: {fbJson}\n\n", cts.Token);
                    await Response.Body.FlushAsync(cts.Token);
                }

                // Kết thúc Stream bình thường, gửi cờ DONE để nhả Frontend Loader
                await Response.WriteAsync("data: [DONE]\n\n", cts.Token);
                await Response.Body.FlushAsync(cts.Token);

                // Save assistant full message to DB (non-blocking safety)
                try
                {
                    var assistantText = assistantSb.ToString();
                    if (!string.IsNullOrWhiteSpace(assistantText))
                    {
                        _taskQueue.QueueBackgroundWorkItem(ct => SaveAssistantMessageAsync(assistantText, sessionId, ct));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error saving assistant message");
                }
            }
            // Khối Fallback 
            catch (Exception ex) when (ex is TaskCanceledException || ex is HttpRequestException)
            {
                _logger.LogWarning(ex, "Gemini API Streaming Timeout/Error.");
                await WriteStreamEvent(Response, "Hệ thống đang quá tải hoặc kết nối bị gián đoạn. Bạn vui lòng thử lại sau nhé!");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi Server khi xử lý Chatbot Streaming.");
                await WriteStreamEvent(Response, "Có lỗi nội bộ xảy ra.");
            }
        }

        // Hàm tiện ích hỗ trợ nhả Text Event Stream một lần nếu bắt lỗi sớm
        private async Task WriteStreamEvent(HttpResponse response, string message)
        {
            if (!response.HasStarted)
            {
                response.ContentType = "text/event-stream";
                response.Headers["Cache-Control"] = "no-cache";
                response.Headers["Connection"] = "keep-alive";
            }
            var chunkObj = new { text = message };
            await response.WriteAsync($"data: {JsonSerializer.Serialize(chunkObj)}\n\n");
            await response.WriteAsync("data: [DONE]\n\n");
            await response.Body.FlushAsync();
        }

        private async Task<string?> TryGetFaqAnswerAsync(string message, CancellationToken cancellationToken)
        {
            var normalized = message.Trim().ToLower();
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return null;
            }

            var candidates = await _context.ChatbotFaqs
                .AsNoTracking()
                .Where(x => x.IsActive)
                .OrderByDescending(x => x.Priority)
                .ThenBy(x => x.Question)
                .Take(100)
                .ToListAsync(cancellationToken);

            foreach (var faq in candidates)
            {
                // Bỏ qua các FAQ hardcode danh sách vị trí tuyển dụng cũ để luôn lấy danh sách công việc thật mới nhất từ DB
                if (!string.IsNullOrWhiteSpace(faq.Answer) &&
                    (faq.Answer.Contains("đợt tuyển dụng liên tục cho các vị trí chủ lực", StringComparison.OrdinalIgnoreCase) ||
                     faq.Answer.Contains("Công nhân thời vụ, đóng gói và kiểm định sản phẩm", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var question = faq.Question?.Trim().ToLower() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(question)
                    && (normalized.Contains(question) || question.Contains(normalized)))
                {
                    return faq.Answer;
                }

                if (string.IsNullOrWhiteSpace(faq.Keywords))
                {
                    continue;
                }

                var keywords = faq.Keywords
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(x => x.ToLower())
                    .Where(x => x.Length >= 2);

                if (keywords.Any(k => normalized.Contains(k)))
                {
                    return faq.Answer;
                }
            }

            return null;
        }

        private static string NormalizeKeywords(string? rawKeywords)
        {
            if (string.IsNullOrWhiteSpace(rawKeywords))
            {
                return string.Empty;
            }

            var normalized = rawKeywords
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            return string.Join(",", normalized);
        }

        private Guid? GetCurrentUserIdOrNull()
        {
            var claim = User?.Claims?.FirstOrDefault(c => c.Type == "sub"
                || c.Type == ClaimTypes.NameIdentifier
                || c.Type == "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier");

            if (claim == null)
            {
                return null;
            }

            return Guid.TryParse(claim.Value, out var userId) ? userId : null;
        }

        private static string TruncateKeyForLogs(string key)
        {
            if (string.IsNullOrEmpty(key)) return "(empty)";
            if (key.Length <= 8) return key;
            return key.Substring(0, 4) + "..." + key.Substring(key.Length - 4);
        }

        /// <summary>
        /// Helper: Lưu user message vào database
        /// </summary>
        private async Task<ChatMessage?> SaveUserMessageAsync(string message, Guid sessionId, CancellationToken cancellationToken = default)
        {
            try
            {
                // If session row doesn't exist in DB (requires ApplicationId FK),
                // do not attempt to create a placeholder ChatSession here.
                // Instead leave ChatSessionId null so FK is not violated.
                var existingSession = await _context.ChatSessions.FindAsync(new object[] { sessionId }, cancellationToken);

                var chatMessage = new ChatMessage
                {
                    ChatMessageId = Guid.NewGuid(),
                    ChatSessionId = existingSession != null ? sessionId : (Guid?)null,
                    Sender = "user",
                    Message = message,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                _context.ChatMessages.Add(chatMessage);
                await _context.SaveChangesAsync(cancellationToken);

                // Phân loại intent non-blocking: enqueue cho background worker
                _taskQueue.QueueBackgroundWorkItem(ct => ClassifyAndSaveAnalyticsAsync(chatMessage, ct));

                return chatMessage;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error saving user message");
                return null;
            }
        }

        /// <summary>
        /// Helper: Phân loại intent và lưu analytics
        /// </summary>
        private async Task ClassifyAndSaveAnalyticsAsync(ChatMessage message, CancellationToken cancellationToken = default)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<DATNContext>();
                var intentClassifier = scope.ServiceProvider.GetRequiredService<IntentClassifier>();
                var entityExtractor = scope.ServiceProvider.GetRequiredService<EntityExtractor>();

                var sw = Stopwatch.StartNew();

                var intentResult = await intentClassifier.ClassifyAsync(message.Message);
                var entities = await entityExtractor.ExtractAsync(message.Message);

                sw.Stop();

                var analytics = new ChatAnalytics
                {
                    AnalyticsId = Guid.NewGuid(),
                    MessageId = message.ChatMessageId,
                    Intent = intentResult.Intent,
                    IntentConfidence = (decimal)intentResult.Confidence,
                    ResponseTimeMs = (int)sw.ElapsedMilliseconds,
                    EntityCount = entities.Count,
                    EntityConfidence = entities.Count > 0 ? (decimal)entities.Average(e => e.Confidence) : null,
                    CreatedAt = DateTime.UtcNow,
                    WasEscalated = false
                };

                db.ChatAnalytics.Add(analytics);
                await db.SaveChangesAsync(cancellationToken);

                _logger.LogDebug($"[Analytics] Saved for message {message.ChatMessageId}: Intent={intentResult.Intent} ({intentResult.Confidence:P})");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error classifying and saving analytics");
            }
        }

        /// <summary>
        /// Helper: Lưu assistant response message
        /// </summary>
        private async Task<ChatMessage?> SaveAssistantMessageAsync(string message, Guid sessionId, CancellationToken cancellationToken = default)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<DATNContext>();

                var existingSession = await db.ChatSessions.FindAsync(new object[] { sessionId }, cancellationToken);

                var chatMessage = new ChatMessage
                {
                    ChatMessageId = Guid.NewGuid(),
                    ChatSessionId = existingSession != null ? sessionId : (Guid?)null,
                    Sender = "assistant",
                    Message = message,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                db.ChatMessages.Add(chatMessage);
                await db.SaveChangesAsync(cancellationToken);

                return chatMessage;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error saving assistant message");
                return null;
            }
        }

        private sealed class LatestJobBrief
        {
            public string Title { get; set; } = string.Empty;
            public string DepartmentName { get; set; } = string.Empty;
            public string Location { get; set; } = string.Empty;
            public int NumberOfPositions { get; set; }
            public decimal? SalaryMin { get; set; }
            public decimal? SalaryMax { get; set; }
            public string? Currency { get; set; }
            public string? Description { get; set; }
            public string? Requirements { get; set; }
        }

        private async Task<List<LatestJobBrief>> GetLatestOpenJobsAsync(int take, CancellationToken cancellationToken)
        {
            var utcNow = DateTime.UtcNow;
            return await _context.Jobs
                .AsNoTracking()
                .Include(j => j.DepartmentNavigation)
                .Where(j => j.Status == "OPEN" && !j.IsDeleted && (j.Deadline == null || j.Deadline >= utcNow))
                .OrderByDescending(j => j.CreatedAt)
                .Take(take)
                .Select(j => new LatestJobBrief
                {
                    Title = j.Title,
                    DepartmentName = j.DepartmentNavigation != null ? j.DepartmentNavigation.DepartmentName : (j.Department ?? "Nhà máy"),
                    Location = j.Location ?? "Khu công nghiệp",
                    NumberOfPositions = j.NumberOfPositions ?? 1,
                    SalaryMin = j.SalaryMin,
                    SalaryMax = j.SalaryMax,
                    Currency = j.Currency,
                    Description = j.Description,
                    Requirements = j.Requirements
                })
                .ToListAsync(cancellationToken);
        }

        private async Task<string> GenerateSmartFallbackAnswerAsync(string userMessage, CancellationToken cancellationToken)
        {
            var msg = (userMessage ?? string.Empty).ToLower();

            if (msg.Contains("vị trí") || msg.Contains("việc làm") || msg.Contains("tuyển") || msg.Contains("công việc") ||
                msg.Contains("smt") || msg.Contains("bảo trì") || msg.Contains("plc") || msg.Contains("kỹ sư") ||
                msg.Contains("công nhân") || msg.Contains("qa") || msg.Contains("qc") || msg.Contains("kho") ||
                msg.Contains("xe nâng") || msg.Contains("thông tin") || msg.Contains("lập trình"))
            {
                var latestJobs = await GetLatestOpenJobsAsync(5, cancellationToken);
                if (latestJobs.Any())
                {
                    // Nếu hỏi trúng 1 vị trí cụ thể, ưu tiên hiển thị chi tiết vị trí đó
                    var matchedJob = latestJobs.FirstOrDefault(j =>
                    {
                        var titleLower = j.Title.ToLower();
                        if (msg.Contains(titleLower)) return true;
                        var tokens = titleLower.Split(new[] { ' ', ',', '.', '/', '&', '-', '(', ')' }, StringSplitOptions.RemoveEmptyEntries)
                            .Where(t => t.Length >= 3 && t != "nhân" && t != "viên" && t != "công" && t != "tuyển" && t != "nhà" && t != "máy")
                            .Distinct()
                            .ToList();
                        return tokens.Count >= 2 && tokens.Count(t => msg.Contains(t)) >= 2;
                    });

                    if (matchedJob != null)
                    {
                        var salary = matchedJob.SalaryMin.HasValue || matchedJob.SalaryMax.HasValue
                            ? $"{matchedJob.SalaryMin?.ToString("N0") ?? "Thỏa thuận"} – {matchedJob.SalaryMax?.ToString("N0") ?? "Thỏa thuận"} {matchedJob.Currency ?? "VNĐ"}/tháng"
                            : "Thỏa thuận";
                        return $"Thông tin chi tiết vị trí **{matchedJob.Title}**:\n" +
                               $"• Bộ phận / Phân xưởng: {matchedJob.DepartmentName}\n" +
                               $"• Địa điểm làm việc: {matchedJob.Location}\n" +
                               $"• Số lượng tuyển: {matchedJob.NumberOfPositions} người\n" +
                               $"• Mức thu nhập: {salary}\n" +
                               (!string.IsNullOrWhiteSpace(matchedJob.Description) ? $"• Mô tả: {matchedJob.Description}\n" : "") +
                               (!string.IsNullOrWhiteSpace(matchedJob.Requirements) ? $"• Yêu cầu: {matchedJob.Requirements}\n" : "") +
                               "Bạn có thể bấm ứng tuyển trực tiếp hoặc nộp CV ngay trên hệ thống ATS Industrial!";
                    }

                    var lines = latestJobs.Select((j, idx) =>
                    {
                        var salary = j.SalaryMin.HasValue || j.SalaryMax.HasValue
                            ? $" ({j.SalaryMin?.ToString("N0") ?? "Thỏa thuận"}–{j.SalaryMax?.ToString("N0") ?? "Thỏa thuận"} {j.Currency ?? "VNĐ"})"
                            : " (Lương thỏa thuận)";
                        return $"{idx + 1}. {j.Title} — {j.DepartmentName}{salary} [Tuyển {j.NumberOfPositions} người]";
                    });
                    return $"Hiện tại hệ thống ATS Industrial đang mở tuyển {latestJobs.Count} vị trí mới nhất:\n" +
                           string.Join("\n", lines) +
                           "\n\nBạn muốn xem chi tiết mô tả và yêu cầu của vị trí nào?";
                }
            }

            if (msg.Contains("lương") || msg.Contains("thu nhập") || msg.Contains("thưởng") || msg.Contains("phụ cấp") || msg.Contains("tiền"))
            {
                return "Chế độ thu nhập tại các nhà máy KCN thuộc ATS Industrial được đảm bảo rất cạnh tranh:\n" +
                       "• Thu nhập bình quân: 8.500.000 – 14.000.000 VNĐ/tháng (Công nhân) và 14.000.000 – 25.000.000 VNĐ/tháng (Kỹ sư/Kỹ thuật viên).\n" +
                       "• Phụ cấp chuyên cần: 500.000 – 800.000 VNĐ/tháng.\n" +
                       "• Hỗ trợ ăn ca miễn phí tại nhà ăn công ty đảm bảo VSATTP.\n" +
                       "• Tiền tăng ca (OT): 150% ngày thường, 200% ngày nghỉ và 300% ngày lễ tết theo Luật Lao Động.\n" +
                       "• Lương tháng 13, thưởng sản lượng và quà các dịp lễ tết đầy đủ.";
            }

            if (msg.Contains("hồ sơ") || msg.Contains("giấy tờ") || msg.Contains("khám sức khỏe") || msg.Contains("ksk") || msg.Contains("cccd"))
            {
                return "Để tham gia phỏng vấn và hoàn tất thủ tục tiếp nhận, bạn cần chuẩn bị:\n" +
                       "1. Căn cước công dân (CCCD) gắn chip hợp lệ.\n" +
                       "2. Giấy khám sức khỏe (KSK) khổ A3 có dán ảnh, còn hạn trong vòng 06 tháng.\n" +
                       "3. Sơ yếu lý lịch tự thuật có xác nhận của địa phương.\n" +
                       "4. Bằng cấp/Chứng chỉ nghề (nếu ứng tuyển vị trí kỹ thuật, bảo trì, QA/QC).\n" +
                       "5. Ảnh thẻ 3x4 hoặc 4x6 (2-4 ảnh) làm thẻ nhân viên.";
            }

            if (msg.Contains("thử việc") || msg.Contains("tiếp nhận") || msg.Contains("onboard") || msg.Contains("hợp đồng") || msg.Contains("mã nv") || msg.Contains("mã nhân viên"))
            {
                return "Quy trình tiếp nhận và thử việc tại nhà máy gồm:\n" +
                       "1. Cấp mã nhân viên & mở tài khoản thẻ ngân hàng nhận lương ngay khi đạt điều kiện KSK.\n" +
                       "2. Đào tạo hội nhập, an toàn lao động và hướng dẫn thực hành tại xưởng sản xuất.\n" +
                       "3. Thời gian thử việc: 30 ngày hưởng lương thử việc theo quy định.\n" +
                       "4. Đánh giá thử việc đạt: Ký hợp đồng lao động chính thức dài hạn, hưởng 100% lương và đóng đầy đủ BHXH, BHYT, BHTN.";
            }

            if (msg.Contains("ca") || msg.Contains("giờ làm") || msg.Contains("xe") || msg.Contains("đưa đón") || msg.Contains("bus"))
            {
                return "Thời gian làm việc và phương tiện di chuyển:\n" +
                       "• Ca hành chính: 08:00 – 17:00 (Nghỉ trưa 60 phút).\n" +
                       "• Ca sản xuất 12h (Xoay ca tuần hoặc 2 tuần/lần): Ca ngày (07:30 – 19:30), Ca đêm (19:30 – 07:30).\n" +
                       "• Xe đưa đón: Công ty bố trí hệ thống xe bus đưa đón miễn phí theo nhiều tuyến đường chính từ trung tâm các huyện, tỉnh lân cận về thẳng nhà máy.";
            }

            if (msg.Contains("ký túc xá") || msg.Contains("ktx") || msg.Contains("ở xa") || msg.Contains("nhà trọ") || msg.Contains("chỗ ở"))
            {
                return "Nhà máy có khu Ký túc xá miễn phí dành cho công nhân viên ở xa:\n" +
                       "• Phòng ở sạch sẽ, trang bị điều hòa nhiệt độ, bình nóng lạnh, quạt mát và wifi tốc độ cao.\n" +
                       "• Có bảo vệ an ninh 24/7 và khu vực thể thao, căng tin tiện lợi.";
            }

            return "Chào bạn, tôi là ATS Assistant - Trợ lý Tuyển dụng KCN ATS Industrial. Bạn có thể hỏi tôi về các vị trí việc làm đang tuyển dụng, mức lương thưởng, phụ cấp chuyên cần, thủ tục hồ sơ (CCCD/KSK), xe đưa đón hoặc quy trình thử việc 30 ngày tại nhà máy!";
        }
    }

    public class UpsertChatbotFaqDto
    {
        public string Question { get; set; } = string.Empty;
        public string Answer { get; set; } = string.Empty;
        public string Category { get; set; } = "General";
        public string? Keywords { get; set; }
        public int Priority { get; set; } = 0;
        public bool IsActive { get; set; } = true;
    }

    public class ChatbotFaqAdminDto
    {
        public Guid FaqId { get; set; }
        public string Question { get; set; } = string.Empty;
        public string Answer { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string? Keywords { get; set; }
        public int Priority { get; set; }
        public bool IsActive { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
    }
}
