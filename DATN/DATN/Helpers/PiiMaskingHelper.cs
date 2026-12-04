using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

namespace DATN.Helpers;

/// <summary>
/// Thông tin liên hệ được bóc tách CỤC BỘ trên máy chủ (không gửi cho AI).
/// </summary>
public sealed class CvContactInfo
{
    public string? FullName { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
}

/// <summary>
/// Kết quả ẩn danh hóa văn bản CV trước khi gửi cho AI.
/// </summary>
public sealed class PiiMaskResult
{
    public string MaskedText { get; set; } = string.Empty;
    /// <summary>Số trường dữ liệu cá nhân đã bị che</summary>
    public int RedactedCount { get; set; }
    /// <summary>Số lần che theo từng loại: NAME, EMAIL, PHONE, ADDRESS, DOB, CITIZEN_ID...</summary>
    public Dictionary<string, int> RedactedByType { get; set; } = new();
    /// <summary>
    /// Kết quả tự kiểm tra lại văn bản SAU khi che: nếu còn phát hiện họ tên / email / SĐT / CCCD
    /// thì danh sách này khác rỗng và văn bản KHÔNG được gửi cho AI.
    /// </summary>
    public List<string> ResidualIssues { get; set; } = new();
    /// <summary>Các mục đã được kiểm tra lại (để hiển thị biên bản kiểm tra cho HR)</summary>
    public List<string> VerifiedChecks { get; set; } = new();
    public bool IsSafeForAi => ResidualIssues.Count == 0;
}

/// <summary>
/// Helper ẩn thông tin định danh cá nhân (PII Masking / Blind Screening).
/// Tuân thủ Nghị định 13/2023/NĐ-CP về bảo vệ dữ liệu cá nhân và chống thiên vị khi gọi AI:
/// - Thông tin liên hệ (họ tên, email, SĐT) được bóc tách cục bộ bằng regex, KHÔNG nhờ AI đọc.
/// - Văn bản gửi cho AI đã che: họ tên, email, SĐT, CCCD/CMND, ngày sinh, địa chỉ,
///   giới tính, tình trạng hôn nhân, tôn giáo, dân tộc, đường dẫn mạng xã hội.
/// </summary>
public static class PiiMaskingHelper
{
    /// <summary>Văn bản trích xuất ngắn hơn ngưỡng này được coi là PDF scan dạng ảnh</summary>
    public const int MinReadableTextLength = 50;

    // SĐT Việt Nam: 0xxxxxxxxx hoặc +84/84 + 9 số, chấp nhận dấu cách / chấm / gạch giữa các nhóm số
    private static readonly Regex PhoneRegex = new(
        @"(?<![\d])(?:\(?\+?84\)?[\s.\-]?|0)(?:\d[\s.\-]?){8}\d(?![\d])",
        RegexOptions.Compiled);

    // Số CCCD (12 số) / CMND (9 số), cho phép viết tách nhóm bằng dấu cách
    private static readonly Regex CitizenIdRegex = new(
        @"(?<![\d])(?:\d{3}[\s.]?\d{3}[\s.]?\d{3}[\s.]?\d{3}|\d{9})(?![\d])",
        RegexOptions.Compiled);

    private static readonly Regex EmailRegex = new(
        @"[a-zA-Z0-9_\-\.+]+@[a-zA-Z0-9_\-\.]+\.[a-zA-Z]{2,7}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Ngày sinh: nhãn + ngày tháng năm
    private static readonly Regex DateOfBirthRegex = new(
        @"(?<label>ng[àa]y\s*sinh|sinh\s*ng[àa]y|n[ăa]m\s*sinh|date\s*of\s*birth|d\.?o\.?b\.?|birthday|birth\s*date)\s*[:：\-]?\s*(?<value>\d{1,4}(?:\s*[\/\-.]\s*\d{1,2}(?:\s*[\/\-.]\s*\d{2,4})?)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Ngày dạng dd/mm/yyyy đứng riêng (có thể là ngày sinh không kèm nhãn).
    // Bỏ qua khoảng thời gian "01/09/2023 - 30/12/2023" (mốc dự án/công việc, AI cần để tính kinh nghiệm).
    private static readonly Regex FullDateRegex = new(
        @"(?<![\d])(?<![\-–]\s*)(?:0?[1-9]|[12]\d|3[01])[\/\-.](?:0?[1-9]|1[0-2])[\/\-.](?:19|20)\d{2}(?![\d])(?!\s*[\-–]\s*(?:\d|nay|hiện|present|now))",
        RegexOptions.Compiled);

    // Các trường nhạy cảm theo nhãn: giá trị được che đến hết dòng (tối đa 120 ký tự)
    private static readonly (Regex Regex, string Tag)[] LabeledFields =
    {
        (new Regex(@"(?<label>đ[ịi]a\s*ch[ỉi](?:\s*li[êe]n\s*h[ệe])?|address|n[ơo]i\s*[ởo]|ch[ỗo]\s*[ởo]|th[ưu][ờo]ng\s*tr[úu]|t[ạa]m\s*tr[úu]|qu[êe]\s*qu[áa]n|nguy[êe]n\s*qu[áa]n|n[ơo]i\s*sinh|hometown)\s*[:：\-]\s*(?<value>[^\r\n]{1,120})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase), "[REDACTED_ADDRESS]"),
        (new Regex(@"(?<label>gi[ớo]i\s*t[íi]nh|gender|sex)\s*[:：\-]\s*(?<value>[^\r\n,;|]{1,20})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase), "[REDACTED_GENDER]"),
        (new Regex(@"(?<label>t[ìi]nh\s*tr[ạa]ng\s*h[ôo]n\s*nh[âa]n|h[ôo]n\s*nh[âa]n|marital\s*status)\s*[:：\-]\s*(?<value>[^\r\n,;|]{1,30})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase), "[REDACTED_MARITAL]"),
        (new Regex(@"(?<label>t[ôo]n\s*gi[áa]o|religion)\s*[:：\-]\s*(?<value>[^\r\n,;|]{1,30})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase), "[REDACTED_RELIGION]"),
        (new Regex(@"(?<label>d[âa]n\s*t[ộo]c|ethnicity)\s*[:：\-]\s*(?<value>[^\r\n,;|]{1,30})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase), "[REDACTED_ETHNICITY]"),
    };

    // Họ tên theo nhãn: "Họ và tên: Nguyễn Văn A", "Full name: ..."
    private static readonly Regex LabeledNameRegex = new(
        // Chỉ phần nhãn không phân biệt hoa thường; phần tên bắt buộc viết hoa chữ cái đầu
        @"(?i:h[ọo]\s*(?:v[àa]\s*)?t[êe]n|full\s*name|candidate\s*name|t[êe]n\s*[ứu]ng\s*vi[êe]n)\s*[:：\-]\s*(?<name>\p{Lu}[\p{L}'’]*(?:[ \t]+\p{Lu}[\p{L}'’]*){1,5})",
        RegexOptions.Compiled);

    // Một dòng chỉ gồm 2–6 từ viết hoa chữ cái đầu (thường là họ tên ở đầu CV)
    private static readonly Regex NameLineRegex = new(
        @"^\s*(?<name>\p{Lu}[\p{L}'’]*(?:[ \t]+\p{Lu}[\p{L}'’]*){1,5})\s*$",
        RegexOptions.Compiled);

    // Đường dẫn mạng xã hội / hồ sơ cá nhân
    private static readonly Regex SocialUrlRegex = new(
        @"(?:https?:\/\/)?(?:www\.)?(?:facebook\.com|fb\.com|fb\.me|m\.facebook\.com|zalo\.me|instagram\.com|tiktok\.com|linkedin\.com\/in|twitter\.com|x\.com)\/[^\s,;|)]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Từ thường gặp ở tiêu đề CV, không phải họ tên
    private static readonly HashSet<string> NonNameWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "curriculum", "vitae", "resume", "cv", "hồ", "sơ", "thông", "tin", "cá", "nhân", "mục", "tiêu",
        "kinh", "nghiệm", "học", "vấn", "kỹ", "năng", "dự", "án", "chứng", "chỉ", "sở", "thích", "liên", "hệ",
        "profile", "objective", "experience", "education", "skills", "projects", "contact", "summary",
        "developer", "engineer", "kỹ", "sư", "nhân", "viên", "chuyên", "công", "ty", "trường", "đại",
        "intern", "dev", "fresher", "junior", "senior", "career", "goals", "goal", "personal", "information",
        "technology", "university", "college", "full-stack", "fullstack", "backend", "frontend", "tester",
        "mục", "nghề", "nghiệp", "kế", "toán", "quản", "lý", "trình", "lập", "thực", "tập", "sinh",
    };

    // Một dòng BẮT ĐẦU bằng 2–5 từ viết hoa chữ cái đầu, theo sau là biểu tượng/số (VD: "PHẠM ĐỖ SƠN ✆ 0374...")
    private static readonly Regex NamePrefixRegex = new(
        @"^\s*(?<name>\p{Lu}[\p{L}'’]*(?:[ \t]+\p{Lu}[\p{L}'’]*){1,4})[ \t]*(?=[^\p{L}\s])",
        RegexOptions.Compiled);

    // Tên tỉnh/thành (đã bỏ dấu) dùng nhận diện dòng địa chỉ không có nhãn (VD: "⌂ Cầu Giấy, Hà Nội")
    private static readonly string[] ProvinceNames =
    {
        "ha noi", "hanoi", "ho chi minh", "tp hcm", "tp. hcm", "tphcm", "hcm", "sai gon", "saigon", "da nang", "hai phong", "can tho",
        "an giang", "ba ria", "vung tau", "bac giang", "bac kan", "bac lieu", "bac ninh", "ben tre", "binh dinh",
        "binh duong", "binh phuoc", "binh thuan", "ca mau", "cao bang", "dak lak", "dak nong", "dien bien", "dong nai",
        "dong thap", "gia lai", "ha giang", "ha nam", "ha tinh", "hai duong", "hau giang", "hoa binh", "hung yen",
        "khanh hoa", "kien giang", "kon tum", "lai chau", "lam dong", "lang son", "lao cai", "long an", "nam dinh",
        "nghe an", "ninh binh", "ninh thuan", "phu tho", "phu yen", "quang binh", "quang nam", "quang ngai",
        "quang ninh", "quang tri", "soc trang", "son la", "tay ninh", "thai binh", "thai nguyen", "thanh hoa",
        "thua thien hue", "hue", "tien giang", "tra vinh", "tuyen quang", "vinh long", "vinh phuc", "yen bai",
    };

    private static readonly Regex LocationSegmentRegex = new(
        @"^[a-z0-9 ,./\-()]{0,60}?\b(?:" + string.Join("|", ProvinceNames.Select(Regex.Escape)) + @")\b(?:\s*,?\s*(?:viet\s*nam|vietnam))?\.?$",
        RegexOptions.Compiled);

    // Từ cho thấy đoạn đó là tên tổ chức (công ty / trường) chứ không phải địa chỉ cá nhân
    private static readonly Regex OrganizationHintRegex = new(
        @"\b(?:cong ty|company|truong|university|dai hoc|cao dang|college|jsc|ltd|corp|tap doan|ngan hang|bank|group|vien)\b",
        RegexOptions.Compiled);

    private const string BulletChars = "•-–—*◦▪·●■►▶✓✔+>○";

    private static readonly HashSet<string> FileNameStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "cv", "topcv", "top", "resume", "vn", "com", "pdf", "hoso", "ho", "so", "ung", "vien", "dotnet", "net", "java",
        "developer", "dev", "intern", "fresher", "final", "new", "ban", "moi", "update", "english", "en", "vi",
    };

    /// <summary>
    /// Trích xuất văn bản PDF có giữ xuống dòng (ghép các chữ theo tọa độ dòng),
    /// để nhận diện được các dòng "Họ tên:", "Địa chỉ:"...
    /// </summary>
    public static string ExtractPdfText(byte[] pdfBytes)
    {
        using var stream = new System.IO.MemoryStream(pdfBytes);
        using var document = PdfDocument.Open(stream);
        var sb = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            var words = page.GetWords().ToList();
            if (words.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(page.Text)) sb.AppendLine(page.Text);
                continue;
            }

            // Gom các chữ cùng một dòng (chênh lệch đáy khung chữ nhỏ hơn nửa chiều cao chữ)
            var lines = new List<List<UglyToad.PdfPig.Content.Word>>();
            foreach (var w in words.OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left))
            {
                var tolerance = Math.Max(2.0, w.BoundingBox.Height * 0.5);
                var line = lines.FirstOrDefault(l => Math.Abs(l[0].BoundingBox.Bottom - w.BoundingBox.Bottom) <= tolerance);
                if (line == null) lines.Add(new List<UglyToad.PdfPig.Content.Word> { w });
                else line.Add(w);
            }

            foreach (var line in lines)
            {
                sb.AppendLine(string.Join(" ", line.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)));
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Bóc tách thông tin liên hệ cục bộ (không dùng AI): họ tên, email, SĐT.
    /// </summary>
    public static CvContactInfo ExtractContactInfo(string? cvText, string? fallbackName = null, string? fileName = null)
    {
        var info = new CvContactInfo();
        if (!string.IsNullOrWhiteSpace(cvText))
        {
            cvText = cvText.Normalize(NormalizationForm.FormC);
            var email = EmailRegex.Match(cvText);
            if (email.Success) info.Email = email.Value.Trim();

            var phone = PhoneRegex.Match(cvText);
            if (phone.Success) info.Phone = NormalizePhone(phone.Value);

            info.FullName = FindCandidateName(cvText, GetNameHintFromFileName(fileName));
        }

        if (string.IsNullOrWhiteSpace(info.FullName) && !string.IsNullOrWhiteSpace(fallbackName))
            info.FullName = fallbackName.Trim();

        return info;
    }

    /// <summary>
    /// Ẩn danh hóa văn bản CV trước khi gửi cho AI.
    /// </summary>
    /// <param name="rawText">Văn bản gốc trích từ CV</param>
    /// <param name="knownNames">Các họ tên đã biết của ứng viên (từ form nộp hồ sơ / CSDL) để che mọi lần xuất hiện</param>
    public static PiiMaskResult MaskForAi(string? rawText, IEnumerable<string?>? knownNames = null, string? fileName = null)
    {
        var result = new PiiMaskResult();
        if (string.IsNullOrWhiteSpace(rawText)) return result;

        var text = rawText.Normalize(NormalizationForm.FormC);
        var byType = result.RedactedByType;
        void Hit(string type) => byType[type] = byType.TryGetValue(type, out var n) ? n + 1 : 1;

        string Replace(Regex regex, string input, string type)
        {
            return regex.Replace(input, _ => { Hit(type); return $"[REDACTED_{type}]"; });
        }

        // 1. Họ tên: tên đã biết + tên nhận diện trong CV + gợi ý từ tên file.
        //    So khớp KHÔNG phân biệt dấu & hoa thường: "Phạm Đỗ Sơn" che được cả "PHẠM ĐỖ SƠN", "Pham Do Son".
        var hint = GetNameHintFromFileName(fileName);
        var names = (knownNames ?? Enumerable.Empty<string?>())
            .Append(FindCandidateName(text, hint))
            .Append(hint)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!.Trim())
            .Where(n => n.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var range in FindNameRanges(text, names).OrderByDescending(r => r.Start))
        {
            text = text[..range.Start] + "[REDACTED_NAME]" + text[(range.Start + range.Length)..];
            Hit("NAME");
        }

        // 2. Email và đường dẫn mạng xã hội (trước SĐT để số trong email không bị bắt nhầm)
        text = Replace(EmailRegex, text, "EMAIL");
        text = Replace(SocialUrlRegex, text, "SOCIAL_URL");

        // 3. Ngày sinh có nhãn, sau đó các trường nhạy cảm theo nhãn
        text = DateOfBirthRegex.Replace(text, m => { Hit("DOB"); return m.Groups["label"].Value + ": [REDACTED_DOB]"; });
        foreach (var (regex, tag) in LabeledFields)
        {
            var type = tag.Substring("[REDACTED_".Length).TrimEnd(']');
            text = regex.Replace(text, m => { Hit(type); return m.Groups["label"].Value + ": " + tag; });
        }

        // 4. Dòng địa chỉ không có nhãn, chỉ có biểu tượng (⌂ Cầu Giấy, Hà Nội)
        text = MaskUnlabeledLocations(text, () => Hit("ADDRESS"));

        // 5. SĐT, CCCD/CMND, ngày tháng năm đầy đủ còn sót
        text = Replace(PhoneRegex, text, "PHONE");
        text = Replace(CitizenIdRegex, text, "CITIZEN_ID");
        text = Replace(FullDateRegex, text, "DATE");

        result.MaskedText = text;
        result.RedactedCount = byType.Values.Sum();

        // 6. TỰ KIỂM TRA LẠI: quét văn bản đã che xem còn sót dữ liệu cá nhân không
        VerifyMasked(result, names);
        return result;
    }

    /// <summary>
    /// Quét lại văn bản đã che. Mục nào còn sót được đưa vào ResidualIssues → không gửi AI.
    /// </summary>
    private static void VerifyMasked(PiiMaskResult result, IReadOnlyCollection<string> names)
    {
        var text = result.MaskedText;

        if (EmailRegex.IsMatch(text)) result.ResidualIssues.Add("Còn sót địa chỉ email");
        else result.VerifiedChecks.Add("Không còn địa chỉ email");

        if (PhoneRegex.IsMatch(text)) result.ResidualIssues.Add("Còn sót số điện thoại");
        else result.VerifiedChecks.Add("Không còn số điện thoại");

        if (CitizenIdRegex.IsMatch(text)) result.ResidualIssues.Add("Còn sót dãy số giống CCCD/CMND");
        else result.VerifiedChecks.Add("Không còn số CCCD/CMND");

        if (SocialUrlRegex.IsMatch(text)) result.ResidualIssues.Add("Còn sót liên kết mạng xã hội");
        else result.VerifiedChecks.Add("Không còn liên kết mạng xã hội");

        if (names.Count == 0)
        {
            result.ResidualIssues.Add("Không xác định được họ tên ứng viên để che – cần HR kiểm tra thủ công");
        }
        else if (FindNameRanges(text, names).Any())
        {
            result.ResidualIssues.Add("Còn sót họ tên ứng viên");
        }
        else
        {
            result.VerifiedChecks.Add("Không còn họ tên ứng viên (so khớp cả có dấu / không dấu / viết hoa)");
        }

        var foldedLines = Fold(text).Split('\n');
        var hasLocation = foldedLines.Select((line, i) => FindPersonalLocations(line, i).Any()).Any(x => x);
        if (hasLocation) result.ResidualIssues.Add("Còn sót dòng địa chỉ");
        else result.VerifiedChecks.Add("Không còn dòng địa chỉ cá nhân");
    }

    /// <summary>
    /// Giữ tương thích với code cũ: chỉ trả về văn bản đã che.
    /// </summary>
    public static string MaskSensitivePii(string? rawText) => MaskForAi(rawText).MaskedText;

    private static string? FindCandidateName(string text, string? fileNameHint = null)
    {
        // 1. Tên trong tên file (VD "Pham-Do-Son-CV.pdf") xuất hiện trong CV → lấy đúng chữ có dấu trong CV
        if (!string.IsNullOrWhiteSpace(fileNameHint))
        {
            var range = FindNameRanges(text, new[] { fileNameHint }).FirstOrDefault();
            if (range.Length > 0) return CleanName(text.Substring(range.Start, range.Length));
        }

        // 2. Có nhãn "Họ và tên:"
        var labeled = LabeledNameRegex.Match(text);
        if (labeled.Success) return CleanName(labeled.Groups["name"].Value);

        // 3. Không có nhãn: dòng (trong 12 dòng đầu) chỉ gồm họ tên, hoặc bắt đầu bằng họ tên rồi tới biểu tượng
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(12))
        {
            var m = NameLineRegex.Match(line);
            if (!m.Success) m = NamePrefixRegex.Match(line);
            if (!m.Success) continue;
            var words = m.Groups["name"].Value.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Any(w => NonNameWords.Contains(w))) continue;
            return CleanName(m.Groups["name"].Value);
        }
        return null;
    }

    /// <summary>
    /// Lấy gợi ý họ tên từ tên file: "Pham-Do-Son-TopCV.vn-200626.pdf" → "Pham Do Son".
    /// </summary>
    public static string? GetNameHintFromFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var baseName = System.IO.Path.GetFileNameWithoutExtension(fileName);
        // Tách cả kiểu viết liền "PhamDoSon"
        baseName = Regex.Replace(baseName, @"(?<=\p{Ll})(?=\p{Lu})", " ");
        var tokens = new List<string>();
        foreach (var raw in Regex.Split(baseName, @"[\s_\-.]+"))
        {
            if (raw.Length == 0) continue;
            if (raw.Any(char.IsDigit) || FileNameStopWords.Contains(raw) || !raw.All(char.IsLetter)) break;
            tokens.Add(raw);
            if (tokens.Count == 5) break;
        }
        return tokens.Count >= 2 ? string.Join(" ", tokens) : null;
    }

    /// <summary>Bỏ dấu tiếng Việt + chữ thường, GIỮ NGUYÊN độ dài chuỗi (để ánh xạ vị trí về văn bản gốc).</summary>
    private static string Fold(string s)
    {
        var chars = new char[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == 'đ' || c == 'Đ') { chars[i] = 'd'; continue; }
            if (c < 128) { chars[i] = char.ToLowerInvariant(c); continue; }
            var d = c.ToString().Normalize(NormalizationForm.FormD);
            chars[i] = char.ToLowerInvariant(d[0]);
        }
        return new string(chars);
    }

    /// <summary>Tìm mọi vị trí xuất hiện của các họ tên (không phân biệt dấu / hoa thường)</summary>
    private static List<(int Start, int Length)> FindNameRanges(string text, IEnumerable<string> names)
    {
        var folded = Fold(text);
        var ranges = new List<(int Start, int Length)>();
        foreach (var name in names.OrderByDescending(n => n.Length))
        {
            var tokens = Fold(name.Normalize(NormalizationForm.FormC)).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2) continue;
            var pattern = @"(?<![\p{L}\d])" + string.Join(@"\s+", tokens.Select(Regex.Escape)) + @"(?![\p{L}\d])";
            foreach (Match m in Regex.Matches(folded, pattern))
            {
                if (ranges.Any(r => m.Index < r.Start + r.Length && r.Start < m.Index + m.Length)) continue;
                ranges.Add((m.Index, m.Length));
            }
        }
        return ranges;
    }

    /// <summary>Cắt một dòng thành các đoạn theo biểu tượng (⌂ ✆ ✉ |...) để tìm đoạn là địa chỉ</summary>
    private static IEnumerable<(int Start, int Length, string Folded)> SplitLocationSegments(string foldedLine)
    {
        int start = 0;
        for (int i = 0; i <= foldedLine.Length; i++)
        {
            var isSep = i == foldedLine.Length
                || !(char.IsLetterOrDigit(foldedLine[i]) || foldedLine[i] == ' ' || ",./-()\r".Contains(foldedLine[i]));
            if (!isSep) continue;
            if (i > start)
            {
                var seg = foldedLine[start..i];
                var trimmedStart = start + (seg.Length - seg.TrimStart().Length);
                var trimmed = seg.Trim();
                if (trimmed.Length > 0) yield return (trimmedStart, trimmed.Length, trimmed);
            }
            start = i + 1;
        }
    }

    private static bool IsPersonalLocation(string foldedSegment) =>
        foldedSegment.Length <= 70
        && LocationSegmentRegex.IsMatch(foldedSegment)
        && !OrganizationHintRegex.IsMatch(foldedSegment);

    /// <summary>
    /// Đoạn địa chỉ cá nhân: đứng sau một biểu tượng (⌂, 📍...) hoặc đứng riêng một dòng ở phần đầu CV
    /// (tránh che nhầm địa điểm công ty trong phần kinh nghiệm).
    /// </summary>
    private static IEnumerable<(int Start, int Length, string Folded)> FindPersonalLocations(string foldedLine, int lineIndex)
    {
        var segments = SplitLocationSegments(foldedLine).ToList();
        foreach (var seg in segments)
        {
            if (!IsPersonalLocation(seg.Folded)) continue;
            // "Dự án DDCI Hà Tĩnh: ..." là nhãn/tiêu đề, không phải địa chỉ
            var after = foldedLine[(seg.Start + seg.Length)..].TrimStart();
            if (after.StartsWith(':')) continue;
            // Biểu tượng liên hệ (⌂ 📍 ...) đứng trước; dấu đầu dòng (• - * ...) không tính
            var before = foldedLine[..seg.Start].TrimEnd();
            var precededBySymbol = before.Length > 0 && !BulletChars.Contains(before[^1]);
            var aloneOnLine = segments.Count == 1 && lineIndex < 40;
            if (precededBySymbol || aloneOnLine) yield return seg;
        }
    }

    private static string MaskUnlabeledLocations(string text, Action onHit)
    {
        var lines = text.Split('\n');
        for (int li = 0; li < lines.Length; li++)
        {
            var line = lines[li];
            var segments = FindPersonalLocations(Fold(line), li)
                .OrderByDescending(seg => seg.Start)
                .ToList();
            foreach (var seg in segments)
            {
                line = line[..seg.Start] + "[REDACTED_ADDRESS]" + line[(seg.Start + seg.Length)..];
                onHit();
            }
            lines[li] = line;
        }
        return string.Join("\n", lines);
    }

    private static string CleanName(string name)
    {
        var words = name.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        // Viết hoa toàn bộ (NGUYỄN VĂN A) -> Nguyễn Văn A
        if (words.All(w => w == w.ToUpperInvariant()))
        {
            words = words.Select(w => w.Length > 1 ? w[0] + w[1..].ToLowerInvariant() : w).ToArray();
        }
        return string.Join(" ", words);
    }

    private static string NormalizePhone(string raw)
    {
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("84") && digits.Length == 11) digits = "0" + digits[2..];
        return digits;
    }
}
