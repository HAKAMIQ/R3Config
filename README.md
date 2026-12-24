# R3Config

R3Config is a free, open-source Windows companion for RPCS3: per-game settings recommendations, Game / Canary / Artemis patches, compatibility checks, and backup before every change.

برنامج R3Config مجاني ومفتوح المصدر لنظام Windows، يساعد مستخدمي RPCS3 في مراجعة إعدادات كل لعبة وتوصياتها، وإدارة باتشات Game / Canary / Artemis، وفحص التوافق، مع التحقق والنسخ الاحتياطي قبل أي تعديل.

**[Download · التحميل](https://github.com/HAKAMIQ/R3Config/releases/latest)** — extract the portable ZIP anywhere and run `R3Config.exe`. No installation.

**[Guides · الأدلة](https://github.com/HAKAMIQ/R3Config/wiki)** — installation, a quick start, every tab, and troubleshooting, in English and Arabic.

## How to use · طريقة الاستخدام

1. Close RPCS3. Click **Browse**, pick `rpcs3.exe` itself, then click **Analyze RPCS3 data**.
2. Pick a game, review the recommendations, and apply the settings or patches you want.
3. Click **Play Game** on the game's card. It starts the selected game without the RPCS3 window, with your changes applied.
4. Close RPCS3, then click **Analyze RPCS3 data** again. This reads what RPCS3 recorded during the run, such as the game's PPU hash and any new crash in its log, so hash-matched patches and diagnostics are up to date.

1. أغلق RPCS3. اضغط «استعراض» واختر ملف `rpcs3.exe` نفسه، ثم اضغط «تحليل بيانات RPCS3».
2. اختر اللعبة وراجع التوصيات، وطبّق الإعدادات أو الباتشات المطلوبة.
3. اضغط «تشغيل اللعبة» في بطاقة اللعبة؛ فتعمل اللعبة المحددة من دون نافذة RPCS3 وبالتعديلات المطبقة.
4. أغلق RPCS3 ثم اضغط «تحليل بيانات RPCS3» من جديد؛ فإعادة التحليل تقرأ ما سجّله RPCS3 أثناء التشغيل، مثل بصمة PPU للعبة وأي تعطل جديد في السجل، حتى تُطابَق الباتشات بالبصمة وتظهر التشخيصات المحدّثة.

## Requirements · المتطلبات

Windows 10 or 11 (x64) and a local RPCS3 installation. The package is self-contained and includes the .NET runtime, so you do not need to install .NET. It is not code-signed: if SmartScreen appears, verify the ZIP against the SHA-256 published on its release page, then choose **More info** and **Run anyway**.

نظام Windows 10 أو 11 (x64) مع نسخة RPCS3 مثبتة على الجهاز. الحزمة مستقلة وتتضمن بيئة تشغيل Microsoft .NET، فلا حاجة لتثبيتها بشكل منفصل. وهي غير موقّعة رقمياً؛ إذا ظهر تحذير SmartScreen فتحقق من بصمة SHA-256 المنشورة في صفحة الإصدار، ثم اختر **More info** ثم **Run anyway**.

## Safety · الأمان

Game files and the official patch.yml are never modified. A patch is applied only after you select it and the serial, version, and executable hash match. Existing files are backed up before every write and can be restored.

لا تُعدَّل ملفات الألعاب ولا ملف patch.yml الرسمي. ولا يُطبَّق أي باتش إلا بعد اختيارك له ومطابقة الرقم التسلسلي والإصدار وبصمة الملف التنفيذي. وتُؤخذ نسخة احتياطية قبل كل كتابة ويمكن استعادتها.

## Build

```
.\Script\RelTest.cmd -Configuration Release
.\Script\PortPub.cmd -Rpcs3Path "C:\path\to\rpcs3"
```

Developer details: [docs/Build.md](docs/Build.md).

## License

Copyright (C) 2026 HAKAMIQ. Licensed under the [GNU GPL v3 or later](LICENSE). Bundled third-party materials keep their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

R3Config is not affiliated with the RPCS3 project and does not include RPCS3, PlayStation firmware, or games.
