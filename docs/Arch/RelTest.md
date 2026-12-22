# الاختبار والنشر

## Runner

`Tst/R3Test.csproj` console smoke/regression runner. `Tst/Program.cs` هو نقطة
الدخول واختيار أوضاع التشغيل فقط. `Tst/TestRunner.cs` يملك اسم الاختبار الجاري
وتنفيذ `RunCase`/`RunValue` وتقرير الفشل، و`Tst/TestContext.cs` يملك دورة حياة
مجلد الاختبار المؤقت، و`Tst/TestAssert.cs` يملك مساعدات assertions العامة،
و`Tst/TestFixtures.cs` يملك الـfixtures والبنى المشتركة الحتمية. اختبارات
الـsmoke/regression القديمة مقسمة حسب المسؤولية داخل `Tst/` في ملفات
`Program.<area>.cs`. كل method جديد يجب أن يُستدعى من sequence واضح أو suite
`Run()`؛ وجوده وحده لا يشغله. يمنع عقد المعمارية رجوع `Program.cs` إلى monolith،
إعادة runner/context/assert state إليه، أو تضخم أي partial suite خارج الحد المتفق عليه.

كل mutation test يستخدم temp RPCS3 tree. المسار الحقيقي، إن مُرر للـ runner،
مخصص لعقد integration read-only فقط.

## عقد toolchain

`global.json` ملف مصدر دائم وليس ملفا مؤقتا للاختبارات. هو مصدر الحقيقة لنسخة
SDK الدقيقة ويستخدم `rollForward=disable`. كل سكربت .NET داخل المستودع يعمل من
repo root حتى يكون حل SDK حتميا. `Script/R3Toolchain.ps1` يملك التحقق من SDK
وتشغيل dotnet وتشغيل PowerShell child processes وتشغيل executables؛ لا تكرر هذه
الوظائف في كل سكربت.

عقد R3Config الحالي workload-free: المشاريع تستخدم `net8.0` و
`net8.0-windows`/WPF فقط. لذلك `R3Toolchain.ps1` يعطل
`MSBuildEnableWorkloadResolver` داخل كل استدعاء dotnet فقط ثم يعيد قيمة البيئة
السابقة في `finally`. هذا يعزل المشروع عن workload manifests المثبتة على الجهاز
لمشاريع اخرى. قبل التعطيل يفحص الـtoolchain كل `*.csproj` ويفشل اذا ظهر
MAUI/Android/iOS/macCatalyst/tvOS/browser/WASM؛ عندها يتغير العقد صراحة بدل اخفاء
workload حقيقي.

`NameChk` اداة build-time وليست منتجا منشورا. يبنى الى DLL ثابت `net8.0` مع
`UseAppHost=false` ثم يشغل بواسطة `dotnet exec`. build output وintermediate output
يوجهان الى system temp بواسطة MSBuild properties ثم يحذفان بعد التنفيذ. قيم
MSBuild directory properties تمر حصرا عبر
`Get-R3MsBuildDirectoryPropertyValue` في `R3Toolchain.ps1` حتى تكون absolute وتنتهي
بـdirectory separator كما يفرض MSBuild. لا تبن هذه القيم يدويا داخل gate ولا تستخدم
`--artifacts-path` لهذا gate لان مسار apphost قد ينفصل عن output الفعلي للمشروع.

## بوابات corpus وprovenance

مصدر الإنتاج canonical للـWiki هو `RPCS3+Wiki-20260920160231.xml` بتاريخ
`2026-09-20` وبصمة SHA-256
`7977CA26176E12DD167241CDE77D68E6CC64CE24CB39C2682FD5E686CA7936C5`
(المثبتة في `WikiSvc.CanonicalSnapshotSha256`). رُقّي Current Wiki من 2026-09-07
بطلب مالك المشروع بعد إثبات الفرق بالـgenerator ومطابقة توليدين بايتًا ببايت.
`App/Data/cat.json` و`App/Data/wiki-notes.json` مولدان معًا من هذا الملف؛
parity الحالية: 8542 سيريالًا و7794 إعدادًا و0 فروق. القيم الملتبسة الأربع وتعارضا
السيريال مستبعدة من الإعدادات؛ ومنذ 2026-11-10 يحمل `cat.json` مدى الويكي الملتبس نصًا في `Hints` لـ13 سيريالًا
(3 صفحات) دون أن يتغير أي سيريال أو إعداد أو قيمة، فبصمة `cat.json` المثبتة في تدقيق الترجمة صارت
`6935DD27F8AA49A30A2CE59B3E1FDF3C52E80E756197ACE985642EB3D09FA622` بدل `48C8E569...`، و`wiki-notes.json` لم يتغير.
انظر [ملاحظات الويكي](WikiEvidence.md).
أي snapshot أحدث يبقى `NEWER_EVIDENCE` فقط ولا يصبح canonical بمجرد تمريره إلى gate.

`RelTest` يفصل المسارين:

- `-WikiXml <path>` يشغل `R3Test.exe --wiki-verify <path>`. إن لم يمرر يقرأ
  `RelTest.ps1` المسار من متغير البيئة `R3_WIKI_XML` على الجهاز الذي يحمل الملف؛ لا يوجد
  مسار افتراضي ثابت. الترتيب: `-WikiXml` ثم `R3_WIKI_XML` ثم `BLOCKED/SKIPPED`. الملف المسمى
  يجب أن يكون `RPCS3+Wiki-20260920160231.xml` ببصمة SHA-256 المثبتة أعلاه، ويُتحقق منها
  قبل البناء ثم مرة ثانية قبل `--wiki-verify`؛ ملف مسمى غير موجود أو ببصمة أخرى يفشل ولا يُتخطى.
  هذا الوضع يرفض أي XML لا يطابق هوية September pinned، ويتحقق أن `App/Data/cat.json`
  يحمل September `DataVersion`/`SourceHash`/`GeneratedAt` قبل مقارنة parity، ثم
  يتحقق أن `App/Data/wiki-notes.json` يحمل المصدر نفسه (hash وتاريخ واسم الملف) ويطابق
  بايتًا ببايت ما يولده هذا المصدر. اختلاف واحد يفشل `WIKI_CANONICAL_PARITY_GATE`.
- `-WikiEvidenceXml <path>` يشغل `R3Test.exe --wiki-delta <path>`. يجب أن يكون
  المصدر أحدث من September وألا يملك hash المصدر canonical. النتيجة تقرير delta فقط؛
  لا يشترط `Differences=0` ولا يعدل provenance أو baseline.

إذا لم يمرر `-WikiXml` ولم يُضبط `R3_WIKI_XML` يطبع `RelTest`
`WIKI_CANONICAL_PARITY_GATE: BLOCKED/SKIPPED` صراحة لأن غياب September XML يمنع
byte-for-byte regeneration (هذا سلوك CI). لا يجوز استخدام snapshot مختلف بدلا منه، ولا يعني نجاح
باقي الاختبارات أن shipped catalog canonical. `PortPub.ps1` يمرر `-RequireWikiParity`، فالنشر
النهائي يتوقف عند `BLOCKED` بدل أن يكمل دون هذه البوابة؛ يمرر الملف بـ `-WikiXml` أو بـ `R3_WIKI_XML`.

## بوابات الخصوصية

- `LOCAL_PATH_LEAKAGE_GATE` في `Script/R3Gates.ps1` يشغله `SrcChk.ps1` على كل ملف نصي في
  المجموعة المتتبعة وفي حزمة المصدر: مسارات ملف المستخدم وجذر المصدر، اسم المستخدم المحلي داخل
  مسار، مجلدات الأدلة المحلية، مسارات الوكلاء المؤقتة وworktrees، والبريد الشخصي. يُسمح ببريد GitHub
  noreply والنطاقات المحجوزة للأمثلة وبالمستخدم الاصطناعي `x` في المسارات ذات الشرطة المائلة.
  الاستثناءات الأخرى جدول صريح في الملف نفسه: ملف وقاعدة ونص محدد لكل استثناء. البريد يُطبع مقنعًا.
- `RELEASE_PRIVACY_GATE` يشغله `PortChk.ps1` عبر `R3Test.exe --release-privacy <release>`: يقرأ
  manifest الحزمة single-file وPE metadata وPDB المضمن أو الخارجي وSourceLink وقيم CallerFilePath
  وملفات ZIP المتداخلة بحدود لعدد الملفات والحجم. assemblies المشروع يجب أن تحول كل مسار مصدر إلى
  `/_/` وأن يشير SourceLink إلى هذا المستودع فقط؛ ملفات Microsoft والمكتبات الخارجية تُفحص فقط
  لعلامات المطور الشخصية. الحالات الاختبارية في `R3Test.exe --privacy-gates-only`.
- ملف التوقيع المنفصل `.p7s` يُفحص لمسارات المطور فقط دون قاعدة البريد، عن قصد: يحمل شهادة الموقّع،
  وبريد الشهادة إن وُجد بيانات هوية عامة تخص الشهادة، لا بيانات المطور الخاصة. أي ملف أو PE أو PDB
  أو أرشيف يتعذر قراءته، أو يتجاوز الحد، يُسجل نتيجة ولا يُتخطى بصمت.
- `PortPub.ps1` يحذف الحزمة السابقة فقط بعد نجاح RelTest (ومعه بوابة الويكي)، فتبقى الحزمة السابقة عند
  فشل RelTest أو حجبه. أما فشل النشر أو التوقيع أو PortChk بعد نجاح RelTest فيترك الحزمة الجديدة ناقصة؛
  الاستبدال ليس معاملة ذرية كاملة.

إعادة بناء catalog canonical تتم فقط من snapshot يمر بهوية September:

```powershell
.\Tst\bin\Release\net8.0-windows\R3Test.exe --wiki-rebuild <september-snapshot.xml> <out.json>
```

`--wiki-rebuild` و`--wiki-verify` و`--wiki-delta` لا يعدلان ملفات المستودع؛ rebuild
يكتب فقط إلى مسار output الممرر.

بوابتا الباتشات الرسمية منفصلتان:

- `OFFICIAL_RUNTIME_COMPATIBILITY_GATE` **إلزامية**. يشغلها `RelTest` دائمًا عبر
  `R3Test.exe --official-runtime-only` ولا تحتاج corpus خارجيًا ولا تقرأ `patch.yml`
  المثبت على الجهاز. تتحقق من الضمانات الحالية للإنتاج: `patch.yml` الخاص بـRPCS3
  للقراءة فقط، وتحليل schema 1.2 يفشل مغلقًا، والبنى غير المدعومة/المجهولة صريحة، وتطابق
  Serial/الإصدار/الـhash صارم، وUnknown لا يساوي Mismatch، وحالة `patch_config.yml`
  محفوظة، والباتشات الرسمية معزولة عن Wiki وCanary وArtemis والمستوردة.
- `OFFICIAL_HISTORICAL_CORPUS_REPLAY` **اختيارية**. `OfficialCorpusT` له identity pinned
  مستقلة (`ExpectedSnapshotDate=2026-08-25`, 897858 bytes، SHA-256
  `45F746AFC3D4EEA2450F32F92769BB555029807497CFF3512B633428EF74E8AD`).
  `RelTest -OfficialPatch <path>` يشغله فقط عند توفير المصدر المطابق. الملف التاريخي
  غير متوفر حاليًا، فتطبع `OFFICIAL_HISTORICAL_CORPUS_REPLAY: NOT_AVAILABLE` وغيابه
  لا يمنع الإصدار. ملف `patch.yml` من
RPCS3 المثبت أو الأحدث لا يصبح canonical تلقائيا ولا يحدّث baseline.

## بيانات بناءات RPCS3 وبيئة التشغيل

- `Rpcs3BuildCatalogT` يتحقق من `App/Data/rpcs3-builds.json` من مخرجات البناء وحدها (لا مجلد تطوير ولا شبكة): صف واحد لكل
  Version+Build وفئة مصدر، كل صف GitHub رابط رسمي يحل إلى نفسه، وكل صف Archive مرجع موثق بلا تنزيل، والتحكم الحقيقي
  `0.0.30-16004` و`0.0.29-15565` (OFFICIAL_URL_MATCH)، وغياب أي مسار محرك تطوير. الأعداد تُطبع ولا تُثبَّت كأرقام في الاختبار.
- `RuntimeContextT` و`RuntimeViewUiT` يغطيان المجال الخامس (حالات الدليل، شروط العتاد، تدفق السياق إلى إعدادات اللعبة، العربية/الإنجليزية،
  الإخفاء الافتراضي للتفاصيل، ومالك واحد لفحص العتاد).
- `HostCpuT` يغطي سياق المعالج بـfixtures اصطناعية (x64 Intel/AMD وهجين وARM64 وبيانات ناقصة والمحاكاة وتحليل بنية النوى وانطباق
  إعدادات RPCS3 وتكامل السياق والعربية)، و`HostCpuT.RunRealHost` اختبار مفصول يقرأ الجهاز الحقيقي ويؤكد invariants فقط.
- `LogDiagT` (المحلل والتوقيعات وقواعد التشخيص والقراءة للقراءة فقط وقاعدة الحالات المشحونة) و`LogDiagViewUiT` (تبويبات
  العرض الأربعة بالعربية والإنجليزية) يغطيان تشخيص السجل؛ `R3Test.exe --log-diag-only` يشغل الأول وحده،
  و`R3Test.exe --log-diag-real <log|log.gz> [serial]` يحلل سجلًا حقيقيًا للقراءة فقط ويطبع الأحداث والتشخيص، و
  `R3Test.exe --gen-diagnostics-kb <indexes> <attachments> <out.json>` يولد قاعدة الحالات (تطوير فقط).
- توليد الكتالوج (تطوير فقط): `R3Test.exe --gen-build-catalog <master.json> <github.csv> <out.json>`.
- قبول قراءة فقط على تثبيت حقيقي: `R3Test.exe --runtime-context-real <rpcs3.exe> [serial]` يشغل مسار التحليل الإنتاجي ويطبع لقطة
  السياق، ويفشل إذا تغير أي ملف config/patches أثناء التشغيل.

## اوامر القبول

```powershell
.\Script\RelTest.cmd -Configuration Release
```

`R3Cfg.slnx` هو solution metadata وليس CLI acceptance target تحت SDK المثبت حاليا.
`Tst/R3Test.csproj` هو جذر verification graph: يشير الى App وCore وArtImport، وApp
يشير الى Core وLangPack. عقد المعمارية يثبت ان هذا الـclosure يساوي مشاريع
`R3Cfg.slnx` حتى لا يسقط مشروع من البناء بصمت.

اختبار اصدار كامل:

```powershell
.\Script\RelTest.cmd -Configuration Release
```

`RelTest` يشغل restore/build على `Tst/R3Test.csproj` ثم `R3Test.exe` الفعلي ثم
`SrcChk`. لا يستخدم `dotnet run` لتشغيل test harness ولا يمرر `R3Cfg.slnx` الى
.NET CLI تحت الـSDK المثبت. wrappers بصيغة CMD هي واجهة Windows المفضلة
لانها تطبق `-NoProfile -ExecutionPolicy Bypass` بصورة ثابتة على PowerShell 5.1.
`PortPub.ps1` لا يعيد اختراع acceptance sequence؛ يستدعي `RelTest.ps1` اولا مع
مسار RPCS3 الحقيقي للقراءة فقط، ثم ينتقل الى restore الخاص بالـruntime وpublish.

portable release يحتاج `-Rpcs3Path` لتشغيل عقد التثبيت الحقيقي read-only.

**قرار المالك (2026-11-10):** لا شهادة Code Signing؛ الحزمة المحمولة تُوزَّع غير
موقّعة. `PortPub.ps1` بدون شهادة يطبع
`Signing skipped: unsigned package (AUTHENTICODE NOT PROVISIONED).` ويكمل، والحماية
للحزمة غير الموقعة هي `SHA256SUMS.txt` داخل الحزمة وملف .sha256 بجانب الـZIP
وفحص PortChk. لأن الحزمة غير موقعة يظهر تحذير SmartScreen عند أول تشغيل، وطريقة
تجاوزه مشروحة في README.md.

مسار التوقيع باقٍ في السكربت ولا يُستخدم إلا إذا مُرّرت شهادة عبر
`-SigningCertificateThumbprint` أو المتغير `R3CONFIG_SIGNING_CERT_THUMBPRINT`: عندها
يلزم `signtool.exe` من Windows SDK مع SHA-256 وRFC 3161 عبر `/tr` و`/td SHA256`،
ثم يُوقّع `SHA256SUMS.txt` كتوقيع CMS منفصل `SHA256SUMS.p7s` وتتحقق بوابة الإصدار من
تطابق بصمة الموقّع للملفين.

## Architecture gates الحالية

`RunArchitectureBoundaryTests` يثبت:

- Core بلا WPF/Lang/Vm/View dependencies؛
- App/Application بلا WPF/ViewModel/View/UiDlg/UiText؛
- ViewModels بلا `File.WriteAllText/Move/Replace/Delete`؛
- ViewModels بلا `System.Windows.Application` ولا `Microsoft.Win32` ولا `OpenFileDialog`/`SaveFileDialog`
  ولا بناء نافذة حوار: كلها تمر عبر adapters العرض `UiDlg` و`UiThread`. أنواع WPF القيمية
  التي يحتاجها الـbinding مثل `TextAlignment` تبقى مسموحة؛
- MainVm موزع على partial files محدودة الحجم؛
- R3Test يبقي CLI routing في `Program.cs` ويفصل runner/context/assert/fixture infrastructure في ملفات مستقلة محدودة الحجم.

`RunMutationGuardTests` يثبت:

- targets داخل config/patches مقبولة؛
- data root خارجي صحيح من `RPCS3_CONFIG_DIR` مقبول؛
- target خارج `config`/`patches` المعلنين أو يخالف layout الخاص بـdata root مرفوض؛
- duplicate target مرفوض؛
- تشغيل RPCS3 يمنع mutation؛
- guarded use case لا ينشئ ملفًا عند الحجب.

لا تحذف هذه الاختبارات لتسهيل refactor. إذا تغير العقد، يلزم قرار معماري موثق.

`Security_Hardening` يثبت:

- عدم وجود PowerShell في Hardware probe؛
- رفض UNC/SMB وWindows device paths؛
- تحميل اللغة من مجلد التطبيق فقط مع حدود JSON ومنع duplicate keys؛
- single-instance gate وpath-derived writer mutex لكل data root؛
- exclusive staging مع فحص canonical/reparse متكرر؛
- منع XML DTD/entity expansion؛
- السماح بحزمة غير موقعة (قرار المالك 2026-11-10) مع بقاء SHA-256 وفحص تسرب المصدر،
  وعند تمرير شهادة: RFC 3161 وsigned manifest.

`RunSecurityClosure` (`Tst/Program.SecurityClosure.cs`، ويمكن تشغيله منفردًا بـ
`R3Test.exe --security-closure-only`) يثبت:

- `patch.yml` يبقى read-only عند فتح جذر RPCS3 عبر junction؛
- writer lock يبقى مملوكًا بعد انتهاء الـthread الذي فحص أول mutation، ويحجب مالكًا
  آخر أو object بنفس الاسم بـ`MutBlock.Locked` دون إسقاط العملية؛
- فشل config/patch قبل commit لا يترك backup snapshot يتيمًا؛
- تصدير الكتالوج يكتب `.json` فقط ولا يكتب عبر hardlink؛
- `PortChk.ps1` يشترط كل ملف منشور في `App/R3App.csproj` ونص GPL-3.0 في `LICENSE`؛
- سكربتات المستودع لا تحمل مسار user profile أو drive ثابتًا.

## اختبارات الأساس الهندسي (P2)

تعمل ضمن التشغيل الافتراضي لـR3Test، ويمكن تشغيل كل مجموعة منفردة. حزم الاختبار
(TngTech.ArchUnitNET 0.13.5 وFsCheck 3.6.0) في `Tst/R3Test.csproj` فقط ولا تنشر مع
البرنامج؛ `Tst/packages.lock.json` يثبت إصداراتها وتبعياتها.

- `R3Test.exe --arch-contracts-only`: سبع قواعد dependency بـArchUnitNET (عزل Core،
  حدود App/Application، ViewModels بلا writers، Composition Root، أنواع الكتابة المحظورة،
  AppFlow بلا IO) مع خط أساس مجمد للدورات بين الأنواع؛ دورة جديدة أو قاعدة مكسورة تفشل.
  ثلاث probes تثبت أن القواعد تلتقط مخالفة حقيقية. لا تحل محل `RunArchitectureBoundaryTests`
  ولا اختبارات Mutation Guard الوظيفية. `R3_ARCH_PRINT_CYCLES=1` يطبع الدورات.
- `R3Test.exe --property-only`: خصائص FsCheck لـ`NclParser` (ثبات، مقاومة المدخلات
  العشوائية، CRLF/CR/BOM، التكرار، الترتيب، رفض القيم غير الصالحة برمزها، حد الحجم).
  البذرة الافتراضية ثابتة (20261214)؛ `R3_FSCHECK_SEED` يقبل رقمًا أو `random`، وكل فشل
  يطبع البذرة والمثال المصغر لإعادة إنتاجه.
- `R3Test.exe --store-faults-only`: حقن أعطال في مخازن R3Config المحلية (ui.json،
  settings.json، hdis.json، مخزن RecSync) داخل مجلد مؤقت معزول: ملف مقفل، للقراءة فقط،
  تعذر إنشاء temp، temp متبقٍ، ملف تالف أو أكبر من الحد أو UTF-8 غير صالح، فشل الاستبدال،
  والاستعادة. كل مخزن يبقي دلالاته: `UiPrefs` و`SetSvc` يبتلعان فشل الكتابة ويبقيان
  الملف القديم، و`HCanDiscoveryStore` و`RecSyncStore` يرفعان الفشل دون تلف.
- `R3Test.exe --characterization-only`: اختبارات توصيف قبل أي refactor:
  كل فرع رفض في `Rpcs3KnowledgeCatalog.Validate` برسالته الحرفية، وgolden SHA-256
  لخرج `NclParser` على كل مدخلات `App/Data/ncl.zip`، ولـ`RecSyncMerge.ApplyConfigApi`
  على fixture الـconfig API، ولقارئ `HCanCat` على `can.yml`. تغير القيمة يفشل ويلزم
  مراجعة السلوك؛ `R3_GOLDEN_PRINT=1` يطبع القيم الحالية لتحديثها عند تغيير مقصود.
- `R3Test.exe --ncl-live-only` و`--ncl-evidence-only`: سباق معاينة NCL (إعادة تشغيل اللعبة نفسها،
  استبدال السجل أو اقتطاعه، تغير PPU hash) وأعطال مراقب الأدلة الحية.
- `R3Test.exe --cheat-discovery-only` و`--snapshot-bridge-only` و`--pine-helper-only`: اكتشاف
  الشفرات التجريبي وجسر اللقطات عبر خادم PINE وهمي فقط. بناء Debug يضيف اختبارات نافذة
  الاكتشاف هنا وفي `--ui-gate-only`. التفاصيل في [CheatDiscovery.md](CheatDiscovery.md).
- `R3Test.exe --memory-map-only` و`--sweep-only`: خريطة ذاكرة اللعبة من السجل والبحث على دفعات،
  على ألعاب اصطناعية فقط، مع اختبارات خصائص تطبع بذرتها (`R3_FSCHECK_SEED`).
- `R3Test.exe --window-input-only`: لا تُرسل ضغطة مفتاح حقيقية إلا إلى نافذة مؤكدة لعملية
  مؤكدة. لا يرسل هذا الاختبار أي مفتاح.

قياس التغطية محلي وغير مفروض (لا threshold): `Script\Coverage.ps1` يشغل R3Test تحت
dotnet-coverage 18.12.0 المثبت كأداة محلية في `.config/dotnet-tools.json`
(`dotnet tool restore`)، ويستبعد المكتبات الخارجية والكود المولد (`*.g.cs`
وسمات GeneratedCode/ExcludeFromCodeCoverage) حسب `Script\Coverage.xml`، ويحفظ snapshot
لمجلد LocalAppData الخاص بـR3Config ويعيده. الخرج في `artifacts\coverage`: تقرير Cobertura
وملخص line/branch لكل مجال.

## Matrix

| المجال | الاختبارات المطلوبة |
|---|---|
| Install/scan | wrong exe، missing، malformed games.yml/SFO، duplicates |
| Hash probe | plain/gzip/cache، bounds، multiple PPU/SPU، ranking |
| Config plan | states/risks/hardware/current=proposed/unreadable |
| Config mutation | preserve unrelated، backup، atomic failure، restore |
| Patch parser | 1.2 schema، types، All، duplicate، partial warnings |
| Merge | resident/bundled، higher/lower/equal، definition conflict |
| Match | serial/version/hash/All/unknown/mismatch/PRX-OVL boundary |
| Compiler | selected-only، dependencies، cycles، groups، entry count |
| Transaction | stage validation، mid-commit failure، rollback، absent target |
| H-Canary | validation، anchors، evidence، round trip، save/delete transaction |
| UI | key parity، XAML smoke، live-language state preservation |
| Architecture | dependency direction، composition، no VM file writes |
| Shipped data | parse، provenance، hash، csproj copy، release required files |

## Test data

- unique system temp directory؛
- minimal RPCS3 tree؛
- deterministic sorting، لا تعتمد على filesystem order؛
- small readable fixtures؛
- generate boundary data بدل تخزين payload ضخم؛
- injectable failpoints للـ writers/transactions؛
- assert before/after file content، لا exception فقط.

## Source verifier

يرفض:

- build/publish folders داخل strict source package؛
- nested ZIP؛
- ملف بيانات التطبيق القديم `cbak.json`؛
- hard-coded local Windows paths؛
- cheats catalog بلا notice/hash/license/provenance lines المطلوبة.

لا تعدل verifier لإخفاء provenance ناقص.

المصدر يرفض أيضًا مواد المفاتيح والأسرار: `.pem/.pfx/.p12/.p8/.key/.snk`، وملفات `.env`/`.dev.vars`،
و`node_modules`، وأي PEM لمفتاح خاص بمحتواه.

`SrcExp.ps1` يستبعد ZIP files عامة، لكن `App/Data/ncl.zip` استثناء shipped وحيد
ومثبت بالـhash/provenance. source handoff يجب ان يحتويه؛ اي ZIP اخر يبقى مرفوضا.

## Portable verifier

يتحقق من required files، executable version، غياب source/debug/emulator payload،
language parity، catalog non-empty، cheats notice، و`SHA256SUMS`.
ويرفض مفاتيح خاصة أو قواعد بيانات محلية أو ملفات المستخدم (`settings.json`، `ui.json`، `hdis.json`)،
ومسارات المطور. فحص الـmanifest
ثنائي الاتجاه: كل سطر يشير إلى ملف داخل مجلد الإصدار وبصمة صحيحة بلا تكرار، وكل
ملف إصدار عدا manifest نفسه يجب أن يكون مدرجًا.

عند إضافة shipped file: csproj + verifier + license/provenance + publish-directory
test، وليس bin test فقط.

## Definition of done

- Release build: 0 errors ويفضل 0 warnings؛
- runner ينتهي بـ `Smoke tests passed.`؛
- architecture/mutation gates ناجحة؛
- source gate ناجح أو failure سابق غير ناتج عن التغيير موثق؛
- release gate إذا تغير packaging/data/version؛
- لا real-install mutation؛
- لا bin/obj/artifacts/local paths في diff.
