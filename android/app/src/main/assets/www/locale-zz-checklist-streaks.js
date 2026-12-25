'use strict';
// PhoneBox interface translations for the Checklist's streaks (#2318).
// Loads after locale-zz-night.js and uses its deep merge (check-release.py parses the literal below).
window.PhoneBoxLocaleData = Object.assign(pbNightMerge(window.PhoneBoxLocaleData || {}, {
  "tr": {"strings": {"w.checklist.streak": "Üst üste gün: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Serileri göster: her öğe için üst üste gün sayısı (her telefon kendi sayar)"}},
  "de": {"strings": {"w.checklist.streak": "Tage in Folge: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Serien anzeigen: Tage in Folge je Eintrag (jedes Handy zählt für sich)"}},
  "fr": {"strings": {"w.checklist.streak": "Jours d'affilée : {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Afficher les séries : jours d'affilée par élément (chaque téléphone compte pour lui)"}},
  "es": {"strings": {"w.checklist.streak": "Días seguidos: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Mostrar rachas: días seguidos de cada elemento (cada teléfono cuenta los suyos)"}},
  "it": {"strings": {"w.checklist.streak": "Giorni di fila: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Mostra le serie: giorni di fila per ogni voce (ogni telefono conta i suoi)"}},
  "pt": {"strings": {"w.checklist.streak": "Dias seguidos: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Mostrar sequências: dias seguidos de cada item (cada telemóvel conta os seus)"}},
  "pt-BR": {"strings": {"w.checklist.streak": "Dias seguidos: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Mostrar sequências: dias seguidos de cada item (cada celular conta os seus)"}},
  "ro": {"strings": {"w.checklist.streak": "Zile la rând: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Afișează seriile: zile la rând pentru fiecare element (fiecare telefon le numără pe ale lui)"}},
  "nl": {"strings": {"w.checklist.streak": "Dagen op rij: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Reeksen tonen: dagen op rij per item (elke telefoon telt voor zich)"}},
  "pl": {"strings": {"w.checklist.streak": "Dni z rzędu: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Pokaż serie: dni z rzędu dla każdej pozycji (każdy telefon liczy osobno)"}},
  "ru": {"strings": {"w.checklist.streak": "Дней подряд: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Показывать серии: дни подряд для каждого пункта (каждый телефон считает свои)"}},
  "el": {"strings": {"w.checklist.streak": "Συνεχόμενες ημέρες: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Εμφάνιση σερί: συνεχόμενες ημέρες για κάθε στοιχείο (κάθε τηλέφωνο μετράει τις δικές του)"}},
  "vi": {"strings": {"w.checklist.streak": "Số ngày liên tiếp: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Hiện chuỗi ngày: số ngày liên tiếp của từng mục (mỗi điện thoại tự đếm)"}},
  "zh": {"strings": {"w.checklist.streak": "连续天数：{n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "显示连续天数：每个项目连续勾选的天数（每部手机各自计算）"}},
  "ja": {"strings": {"w.checklist.streak": "連続日数：{n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "連続記録を表示：項目ごとの連続日数（スマホごとに数えます）"}},
  "ko": {"strings": {"w.checklist.streak": "연속 일수: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "연속 기록 표시: 항목별 연속 일수(휴대폰마다 따로 셉니다)"}},
  "id": {"strings": {"w.checklist.streak": "Hari berturut-turut: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Tampilkan rentetan: hari berturut-turut tiap item (setiap ponsel menghitung sendiri)"}},
  "th": {"strings": {"w.checklist.streak": "วันติดต่อกัน: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "แสดงสถิติต่อเนื่อง: จำนวนวันติดต่อกันของแต่ละรายการ (โทรศัพท์แต่ละเครื่องนับของตัวเอง)"}},
  "uk": {"strings": {"w.checklist.streak": "Днів поспіль: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Показувати серії: дні поспіль для кожного пункту (кожен телефон рахує свої)"}},
  "hi": {"strings": {"w.checklist.streak": "लगातार दिन: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "लगातार दिन दिखाएँ: हर आइटम के लगातार दिन (हर फ़ोन अपने दिन गिनता है)"}},
  "cs": {"strings": {"w.checklist.streak": "Dní v řadě: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "Zobrazit série: dny v řadě u každé položky (každý telefon počítá své)"}},
  "ar": {"strings": {"w.checklist.streak": "أيام متتالية: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "إظهار السلاسل: الأيام المتتالية لكل عنصر (كل هاتف يحسب أيامه)"}},
  "fa": {"strings": {"w.checklist.streak": "روزهای پیاپی: {n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "نمایش روزهای پیاپی برای هر مورد (هر گوشی جداگانه می‌شمارد)"}},
  "zh-Hant": {"strings": {"w.checklist.streak": "連續天數：{n}"}, "catalog": {"Show streaks: days in a row for each item (each phone counts its own)": "顯示連續天數：每個項目連續勾選的天數（每支手機各自計算）"}}
}));
