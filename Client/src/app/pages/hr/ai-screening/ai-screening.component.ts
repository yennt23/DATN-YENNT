import { Component, OnInit, inject, signal, computed } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { DomSanitizer, SafeResourceUrl } from '@angular/platform-browser';
import { ToastService } from '../../../services/toast.service';
import { AuthService } from '../../../services/auth.service';
import { environment } from '../../../../environments/environment';

export interface ActiveCampaign {
  jobId: string;
  title: string;
  department: string;
  departmentCode: string;
  numberOfPositions: number;
  location: string;
  requirements: string;
}

export interface CandidateScreeningResult {
  id: string;
  candidateName: string;
  email: string;
  phone: string;
  fileName: string;
  matchingScore: number;
  skillsScore: number;
  experienceScore: number;
  healthShiftScore: number;
  extractedSkills: string[];
  summaryReview: string;
  strengths: string[];
  weaknesses: string[];
  suggestedRole: string;
  isQualified: boolean;
  /** Analyzed | Need_Manual_Review | AI_Unavailable | Forwarded */
  status: string;
  /** true khi văn bản gửi cho AI đã được ẩn danh (không gửi file PDF gốc) */
  isPiiMasked?: boolean;
  /** Số trường dữ liệu cá nhân đã bị che */
  piiRedactedCount?: number;
  /** Đường dẫn file CV gốc lưu trên máy chủ (chỉ HR/Admin xem, không gửi AI) */
  cvFileUrl?: string | null;
  /** Đúng văn bản đã ẩn danh mà AI nhận được */
  aiInputText?: string | null;
  /** SHA-256 của nội dung gửi AI (trùng với dòng log trên máy chủ) */
  aiInputSha256?: string | null;
  /** Số lần che theo loại: NAME, EMAIL, PHONE, ADDRESS, DOB, CITIZEN_ID... */
  piiRedactedByType?: Record<string, number>;
  /** Các mục máy chủ đã tự kiểm tra lại sau khi che */
  piiVerifiedChecks?: string[];
  /** Dữ liệu cá nhân còn sót → CV bị chặn, không gửi AI */
  piiResidualIssues?: string[];
  /** Lý do chuyển đánh giá thủ công */
  manualReviewReason?: string | null;
  /** Điểm HR/Admin điều chỉnh khi AI đánh giá sai */
  hrOverrideScore?: number | null;
  /** Lý do điều chỉnh / ghi chú kiểm tra của HR */
  hrReviewNote?: string | null;
  /** HR đã sửa họ tên / email / SĐT */
  contactEditedByHr?: boolean;
}

/** Bản nháp chỉnh sửa trong cửa sổ đối chiếu */
interface ReviewDraft {
  candidateName: string;
  email: string;
  phone: string;
  overrideScore: number | null;
  note: string;
}

@Component({
  selector: 'app-ai-screening',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './ai-screening.component.html'
})
export class AiScreeningComponent implements OnInit {
  private http = inject(HttpClient);
  private toastService = inject(ToastService);
  private sanitizer = inject(DomSanitizer);
  public authService = inject(AuthService);

  // ─── Cửa sổ Xem / Đối chiếu (HR/Admin kiểm tra lại kết quả AI) ─────────
  reviewCandidate = signal<CandidateScreeningResult | null>(null);
  reviewTab = signal<'CV' | 'AI_INPUT'>('CV');
  reviewDraft = signal<ReviewDraft>({ candidateName: '', email: '', phone: '', overrideScore: null, note: '' });
  reviewCvUrl = signal<SafeResourceUrl | null>(null);

  // ─── KHU VỰC 1: Cấu hình Trọng số & Chiến dịch ───────────────────────────
  campaigns = signal<ActiveCampaign[]>([]);
  selectedJobId = signal<string>('');
  skillsWeight = signal<number>(40);
  experienceWeight = signal<number>(30);
  healthShiftWeight = signal<number>(30);

  totalWeight = computed(() => {
    return this.skillsWeight() + this.experienceWeight() + this.healthShiftWeight();
  });

  selectedCampaign = computed(() => {
    return this.campaigns().find(c => c.jobId === this.selectedJobId());
  });

  // ─── KHU VỰC 2: Upload Zone & Tiến trình ─────────────────────────────────
  selectedFiles = signal<File[]>([]);
  isDragging = signal<boolean>(false);
  isAnalyzing = signal<boolean>(false);
  progressPercent = signal<number>(0);
  progressStatusText = signal<string>('');

  // ─── KHU VỰC 3: Kết quả Xếp hạng AI ─────────────────────────────────────
  screeningResults = signal<CandidateScreeningResult[]>([]);
  searchKeyword = signal<string>('');
  selectedFilter = signal<'ALL' | 'QUALIFIED' | 'TOP'>('ALL');
  forwardingIds = signal<Set<string>>(new Set());

  filteredResults = computed(() => {
    let list = this.screeningResults();
    const keyword = this.searchKeyword().toLowerCase().trim();

    if (keyword) {
      list = list.filter(r =>
        r.candidateName.toLowerCase().includes(keyword) ||
        r.email.toLowerCase().includes(keyword) ||
        r.extractedSkills.some(s => s.toLowerCase().includes(keyword))
      );
    }

    if (this.selectedFilter() === 'QUALIFIED') {
      list = list.filter(r => this.finalScore(r) >= 70);
    } else if (this.selectedFilter() === 'TOP') {
      list = list.filter(r => this.finalScore(r) >= 80);
    }

    return list;
  });

  ngOnInit(): void {
    this.loadCampaigns();
  }

  loadCampaigns(): void {
    this.http.get<{ success: boolean; data: ActiveCampaign[] }>(`${environment.apiUrl}/AiScreening/campaigns`)
      .subscribe({
        next: (res) => {
          if (res?.success && res.data?.length) {
            this.campaigns.set(res.data);
            this.selectedJobId.set(res.data[0].jobId);
          } else {
            this.setMockCampaigns();
          }
        },
        error: () => {
          this.setMockCampaigns();
        }
      });
  }

  private setMockCampaigns(): void {
    const mocks: ActiveCampaign[] = [
      {
        jobId: '20000000-0000-0000-0000-000000000001',
        title: 'Tuyển 100 Công nhân lắp ráp linh kiện điện tử SMT',
        department: 'Xưởng Sản Xuất',
        departmentCode: 'PROD_LINE',
        numberOfPositions: 100,
        location: 'Khu Công Nghiệp Thăng Long',
        requirements: 'Tốt nghiệp THPT, thị lực tốt, chấp nhận làm xoay ca 12h, có tính kỷ luật cao.'
      },
      {
        jobId: '20000000-0000-0000-0000-000000000002',
        title: 'Tuyển 15 Kỹ sư bảo trì máy móc CNC & Cơ điện',
        department: 'Phòng Kỹ Thuật & Bảo Trì',
        departmentCode: 'TECH_MNT',
        numberOfPositions: 15,
        location: 'Nhà máy số 2',
        requirements: 'Tốt nghiệp Cao đẳng/Đại học Cơ điện tử, đọc sơ đồ mạch điện, bảo dưỡng PLC.'
      },
      {
        jobId: '20000000-0000-0000-0000-000000000003',
        title: 'Tuyển 20 Nhân viên vận hành xe nâng & Thủ kho',
        department: 'Khu Vực Kho & Logistics',
        departmentCode: 'WH_LOGS',
        numberOfPositions: 20,
        location: 'Kho tổng KCN',
        requirements: 'Có chứng chỉ lái xe nâng hàng, kinh nghiệm xuất nhập hàng theo chuẩn 5S/FIFO.'
      }
    ];
    this.campaigns.set(mocks);
    this.selectedJobId.set(mocks[0].jobId);
  }

  // ─── Drag & Drop Handlers ───────────────────────────────────────────────
  onDragOver(event: DragEvent): void {
    event.preventDefault();
    event.stopPropagation();
    this.isDragging.set(true);
  }

  onDragLeave(event: DragEvent): void {
    event.preventDefault();
    event.stopPropagation();
    this.isDragging.set(false);
  }

  onDrop(event: DragEvent): void {
    event.preventDefault();
    event.stopPropagation();
    this.isDragging.set(false);

    if (event.dataTransfer?.files) {
      this.addFiles(Array.from(event.dataTransfer.files));
    }
  }

  onFileInputChange(event: Event): void {
    const input = event.target as HTMLInputElement;
    if (input.files) {
      this.addFiles(Array.from(input.files));
      input.value = ''; // Reset input
    }
  }

  addFiles(files: File[]): void {
    const validPdfs = files.filter(f => f.name.toLowerCase().endsWith('.pdf'));
    if (validPdfs.length < files.length) {
      this.toastService.warning('Định dạng không hỗ trợ', 'Chỉ chấp nhận file hồ sơ định dạng PDF.');
    }

    // Tránh trùng tên file
    const current = this.selectedFiles();
    const existingNames = new Set(current.map(f => f.name));
    const newFiles = validPdfs.filter(f => !existingNames.has(f.name));

    if (newFiles.length > 0) {
      this.selectedFiles.set([...current, ...newFiles]);
      this.toastService.info('Đã tải lên', `Đã thêm ${newFiles.length} file CV PDF vào danh sách sàng lọc.`);
    }
  }

  removeFile(index: number): void {
    const current = [...this.selectedFiles()];
    current.splice(index, 1);
    this.selectedFiles.set(current);
  }

  clearAllFiles(): void {
    this.selectedFiles.set([]);
  }

  formatFileSize(bytes: number): string {
    if (bytes === 0) return '0 B';
    const k = 1024;
    const sizes = ['B', 'KB', 'MB'];
    const i = Math.floor(Math.log(bytes) / Math.log(k));
    return parseFloat((bytes / Math.pow(k, i)).toFixed(1)) + ' ' + sizes[i];
  }

  // ─── Khởi chạy AI Phân tích hàng loạt ────────────────────────────────────
  startAiScreening(): void {
    const files = this.selectedFiles();
    if (files.length === 0) {
      this.toastService.warning('Chưa có hồ sơ', 'Vui lòng chọn hoặc kéo thả ít nhất 1 file CV PDF.');
      return;
    }

    if (!this.selectedJobId()) {
      this.toastService.warning('Chưa chọn chiến dịch', 'Vui lòng chọn Vị trí việc làm cần sàng lọc.');
      return;
    }

    this.isAnalyzing.set(true);
    this.progressPercent.set(10);
    this.progressStatusText.set(`Đang chuẩn bị gửi ${files.length} hồ sơ để phân tích...`);

    const formData = new FormData();
    files.forEach(f => formData.append('files', f));
    formData.append('jobId', this.selectedJobId());
    formData.append('skillsWeight', this.skillsWeight().toString());
    formData.append('experienceWeight', this.experienceWeight().toString());
    formData.append('healthShiftWeight', this.healthShiftWeight().toString());

    // Mô phỏng thanh tiến trình
    const progressInterval = setInterval(() => {
      this.progressPercent.update(p => {
        if (p < 85) {
          const next = p + Math.floor(Math.random() * 15) + 5;
          const currentCv = Math.min(files.length, Math.ceil((next / 100) * files.length));
          this.progressStatusText.set(`Đang đọc và phân tích hồ sơ ${currentCv}/${files.length}...`);
          return next;
        }
        return p;
      });
    }, 450);

    this.http.post<any>(`${environment.apiUrl}/AiScreening/batch-analyze`, formData).subscribe({
      next: (res) => {
        clearInterval(progressInterval);
        this.progressPercent.set(100);
        this.progressStatusText.set('Hoàn tất chấm điểm và xếp hạng!');

        setTimeout(() => {
          this.isAnalyzing.set(false);
          if (res?.data) {
            this.screeningResults.set(res.data);
            this.toastService.success(
              'Sàng lọc hoàn tất',
              `Đã hoàn tất phân tích ${res.data.length} hồ sơ theo tiêu chí chiến dịch.`
            );
          }
        }, 500);
      },
      error: (err) => {
        // Không tạo dữ liệu giả: báo lỗi để HR biết hồ sơ CHƯA được chấm
        clearInterval(progressInterval);
        this.isAnalyzing.set(false);
        this.progressPercent.set(0);
        this.progressStatusText.set('');
        this.toastService.error('Sàng lọc thất bại', this.getErrorMessage(err, 'Không kết nối được máy chủ phân tích CV. Vui lòng thử lại.'));
      }
    });
  }

  // ─── Chuyển trực tiếp vào Hồ Sơ Ứng Tuyển ────────────────────────────────
  forwardToManager(candidate: CandidateScreeningResult): void {
    const deptCode = this.selectedCampaign()?.departmentCode || 'PROD_LINE';
    this.forwardingIds.update(set => new Set(set).add(candidate.id));

    this.http.post(`${environment.apiUrl}/AiScreening/forward-to-manager`, {
      candidateIds: [candidate.id],
      candidates: [candidate],
      jobId: this.selectedJobId(),
      departmentCode: deptCode,
      note: `Ứng viên đạt ${this.finalScore(candidate)} điểm sau sàng lọc.`
    }).subscribe({
      next: () => {
        this.forwardingIds.update(set => { const n = new Set(set); n.delete(candidate.id); return n; });
        this.updateCandidate(candidate.id, { status: 'Forwarded' });
        this.toastService.success(
          'Đã vào Hồ sơ ứng tuyển',
          `Hồ sơ của ${candidate.candidateName} (Điểm: ${this.finalScore(candidate)}/100) đã được chuyển vào Hồ sơ ứng tuyển.`
        );
      },
      error: (err) => {
        this.forwardingIds.update(set => { const n = new Set(set); n.delete(candidate.id); return n; });
        this.toastService.error('Chưa chuyển được hồ sơ', this.getErrorMessage(err, 'Có lỗi khi chuyển hồ sơ. Vui lòng thử lại.'));
      }
    });
  }

  forwardAllTopCandidates(): void {
    // Hồ sơ scan / AI lỗi phải được HR xem thủ công, không chuyển hàng loạt
    const topCandidates = this.screeningResults().filter(r =>
      this.finalScore(r) >= 75 && r.status !== 'Forwarded' && r.status !== 'Need_Manual_Review' && r.status !== 'AI_Unavailable');
    if (topCandidates.length === 0) {
      this.toastService.info('Không có hồ sơ mới', 'Tất cả ứng viên đạt chuẩn đã được chuyển vào Hồ sơ.');
      return;
    }

    const deptCode = this.selectedCampaign()?.departmentCode || 'PROD_LINE';

    this.http.post(`${environment.apiUrl}/AiScreening/forward-to-manager`, {
      candidateIds: topCandidates.map(c => c.id),
      candidates: topCandidates,
      jobId: this.selectedJobId(),
      departmentCode: deptCode,
      note: `Chuyển hàng loạt ${topCandidates.length} ứng viên AI Sàng lọc >= 75 điểm.`
    }).subscribe({
      next: () => {
        const ids = new Set(topCandidates.map(c => c.id));
        this.screeningResults.update(list => list.map(r => ids.has(r.id) ? { ...r, status: 'Forwarded' } : r));
        this.toastService.success(
          'Chuyển hàng loạt thành công',
          `Đã chuyển ${topCandidates.length} hồ sơ đạt chuẩn (>=75đ) vào Hồ sơ ứng tuyển.`
        );
      },
      error: (err) => {
        this.toastService.error('Chưa chuyển được hồ sơ', this.getErrorMessage(err, 'Có lỗi khi chuyển hàng loạt. Vui lòng thử lại.'));
      }
    });
  }

  getScoreBadgeClass(score: number): string {
    if (score >= 80) {
      return 'bg-emerald-50 text-emerald-700 border-emerald-300 dark:bg-emerald-950/40 dark:text-emerald-300 dark:border-emerald-800';
    } else if (score >= 50) {
      return 'bg-amber-50 text-amber-700 border-amber-300 dark:bg-amber-950/40 dark:text-amber-300 dark:border-amber-800';
    } else {
      return 'bg-red-50 text-red-700 border-red-300 dark:bg-red-950/40 dark:text-red-300 dark:border-red-800';
    }
  }

  // ─── Xem / Đối chiếu kết quả AI ─────────────────────────────────────────
  /** Điểm cuối cùng: điểm HR điều chỉnh (nếu có), ngược lại là điểm AI */
  finalScore(c: CandidateScreeningResult): number {
    return c.hrOverrideScore ?? c.matchingScore;
  }

  /** Nhãn tiếng Việt cho từng loại dữ liệu đã che */
  private readonly piiLabels: Record<string, string> = {
    NAME: 'Họ tên', EMAIL: 'Email', PHONE: 'SĐT', ADDRESS: 'Địa chỉ', DOB: 'Ngày sinh', DATE: 'Ngày tháng',
    CITIZEN_ID: 'CCCD/CMND', SOCIAL_URL: 'Mạng xã hội', GENDER: 'Giới tính', MARITAL: 'Hôn nhân',
    RELIGION: 'Tôn giáo', ETHNICITY: 'Dân tộc'
  };

  piiLabel(type: string): string {
    return this.piiLabels[type] || type;
  }

  /** Danh sách [loại, số lần] để hiển thị biên bản ẩn danh */
  piiBreakdown(c: CandidateScreeningResult): { type: string; label: string; count: number }[] {
    return Object.entries(c.piiRedactedByType || {}).map(([type, count]) => ({ type, label: this.piiLabel(type), count }));
  }

  /** Chuỗi tóm tắt cho tooltip: "Họ tên ×1, Email ×1, SĐT ×1" */
  piiSummary(c: CandidateScreeningResult): string {
    return this.piiBreakdown(c).map(b => `${b.label} ×${b.count}`).join(', ');
  }

  /** Tách văn bản AI nhận thành các đoạn, đánh dấu các thẻ [REDACTED_…] để tô màu */
  aiInputSegments(text: string | null | undefined): { text: string; redacted: boolean }[] {
    if (!text) return [];
    return text.split(/(\[REDACTED_[A-Z_]+\])/g).filter(t => t.length > 0)
      .map(t => ({ text: t, redacted: /^\[REDACTED_[A-Z_]+\]$/.test(t) }));
  }

  /** Mở thẳng tab "Văn bản AI đã nhận" khi bấm vào nhãn ẩn danh */
  openPiiEvidence(candidate: CandidateScreeningResult): void {
    this.openReview(candidate);
    this.reviewTab.set('AI_INPUT');
  }

  openReview(candidate: CandidateScreeningResult): void {
    this.reviewCandidate.set(candidate);
    this.reviewTab.set(candidate.cvFileUrl ? 'CV' : 'AI_INPUT');
    this.reviewDraft.set({
      candidateName: candidate.candidateName || '',
      email: candidate.email || '',
      phone: candidate.phone || '',
      overrideScore: candidate.hrOverrideScore ?? null,
      note: candidate.hrReviewNote || ''
    });
    this.reviewCvUrl.set(candidate.cvFileUrl
      ? this.sanitizer.bypassSecurityTrustResourceUrl(`${candidate.cvFileUrl}#toolbar=1&view=FitH`)
      : null);
  }

  closeReview(): void {
    this.reviewCandidate.set(null);
    this.reviewCvUrl.set(null);
  }

  patchDraft(patch: Partial<ReviewDraft>): void {
    this.reviewDraft.update(d => ({ ...d, ...patch }));
  }

  /** Có thay đổi so với kết quả bóc tách / chấm điểm tự động không */
  reviewHasChanges = computed(() => {
    const c = this.reviewCandidate();
    if (!c) return { contact: false, score: false };
    const d = this.reviewDraft();
    const contact = d.candidateName.trim() !== (c.candidateName || '').trim()
      || d.email.trim() !== (c.email || '').trim()
      || d.phone.trim() !== (c.phone || '').trim();
    const score = d.overrideScore !== null && d.overrideScore !== undefined && `${d.overrideScore}` !== ''
      && Number(d.overrideScore) !== c.matchingScore;
    return { contact, score };
  });

  saveReview(): void {
    const c = this.reviewCandidate();
    if (!c) return;
    const d = this.reviewDraft();
    const changes = this.reviewHasChanges();
    const hasOverride = changes.score;
    const scoreNum = hasOverride ? Number(d.overrideScore) : null;

    if (hasOverride && (!Number.isFinite(scoreNum!) || scoreNum! < 0 || scoreNum! > 100)) {
      this.toastService.warning('Điểm không hợp lệ', 'Điểm điều chỉnh phải từ 0 đến 100.');
      return;
    }
    if ((hasOverride || changes.contact || c.contactEditedByHr) && !d.note.trim()) {
      this.toastService.warning('Thiếu lý do', 'Vui lòng ghi lý do điều chỉnh để lưu vết kiểm tra.');
      return;
    }
    if (d.email.trim() && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(d.email.trim())) {
      this.toastService.warning('Email không hợp lệ', 'Vui lòng kiểm tra lại địa chỉ email.');
      return;
    }

    const contactEdited = !!c.contactEditedByHr || changes.contact;
    const finalScore = scoreNum ?? c.matchingScore;
    this.updateCandidate(c.id, {
      candidateName: d.candidateName.trim() || c.candidateName,
      email: d.email.trim(),
      phone: d.phone.trim(),
      hrOverrideScore: scoreNum,
      hrReviewNote: d.note.trim() || null,
      contactEditedByHr: contactEdited,
      isQualified: finalScore >= 70
    });
    // Sắp xếp lại theo điểm cuối cùng
    this.screeningResults.update(list => [...list].sort((a, b) => this.finalScore(b) - this.finalScore(a)));
    this.closeReview();
    this.toastService.success('Đã lưu kết quả kiểm tra', 'Thông tin sẽ được ghi vào nhật ký khi chuyển hồ sơ.');
  }

  /** Bỏ điều chỉnh, quay về đúng kết quả AI */
  resetReviewScore(): void {
    this.patchDraft({ overrideScore: null });
  }

  private updateCandidate(id: string, patch: Partial<CandidateScreeningResult>): void {
    this.screeningResults.update(list => list.map(r => r.id === id ? { ...r, ...patch } : r));
    const current = this.reviewCandidate();
    if (current?.id === id) this.reviewCandidate.set({ ...current, ...patch });
  }

  private getErrorMessage(err: any, fallback: string): string {
    if (err?.status === 401 || err?.status === 403) return 'Bạn không có quyền sử dụng chức năng sàng lọc (chỉ HR/Admin).';
    return err?.error?.message || fallback;
  }
}
