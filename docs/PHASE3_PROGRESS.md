# TBD Movies — Phase 3 Progress & Handoff

- **Current Baseline**: Schema `v31` (`DatabaseMigrator.LatestVersion = 31`), `1,628` Windows CI tests passing (`0` warnings, `0` errors), branch `codex`.
- **Completed in Phase 2**: Items 1–6 and 8–10 (Trakt sync fixes, TV parity + context menu, Library filters + shortcuts + batch actions, Movie collections, Personal 1–10 ratings + Trakt sync, Upcoming episodes + Trakt calendar, Statistics page, UI thread perf cleanup, Playback resume position + Trakt `sync/playback`).

---

## Phase 3 Task List

- [x] **1. حفظ حجم وموضع النافذة وحالة المكتبة** (حفظ أبعاد وموضع النافذة وحالة التكبير عند الإغلاق، وحفظ آخر فرز وفلاتر في صفحة المكتبة).
- [ ] **2. لغة الميتاداتا العربية في مصدر البيانات** (جلب الأوصاف والعناوين من TMDB بلغة التطبيق المختارة مع الرجوع للإنجليزية تلقائيًا عند عدم توفر النص العربي).
- [ ] **3. إظهار التقييم الشخصي على البطاقات والفرز به** (عرض شارة التقييم الشخصي على بطاقات المكتبة وإضافة خيار الفرز والتصفية حسب التقييم).
- [ ] **4. مراقبة مجلد التنزيلات تلقائيًا في الخلفية** *(البند السابع المؤجل من المرحلة الثانية)* (تفعيل مراقب المجلدات في الخلفية مع تأجيل الملفات قيد التحميل واستيراد المطابقات الأكيدة تلقائيًا دون الحاجة لفتح صفحة الإضافة، مع زر فحص سريع).
- [ ] **5. تحسينات الأمان السريعة وتحديث التوثيق**:
  - [x] تحديث التوثيق ليطابق مخطط `v31` وعدد الاختبارات الفعلي (`1,628`) وتنظيف الملفات المؤقتة.
  - [ ] حصر مسار الاستعادة داخل مجلد النسخ الاحتياطي وتحسين تسجيل الأخطاء الأمنية وإضافة فحوصات الأمان التلقائية في GitHub (`Dependabot` / `CodeQL`).
