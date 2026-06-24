<h1 align="center">🤖 Revit AI Assistant (PoC)</h1>

<p align="center">
  <strong>เครื่องมือต้นแบบสำหรับเชื่อมต่อ Generative AI เข้ากับ Autodesk Revit เพื่อช่วยถามตอบ อ่านข้อมูลโมเดล ถอดปริมาณ และทดลองสั่งแก้ Parameter อย่างปลอดภัย</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Revit%20API-2024-blue?style=for-the-badge&logo=autodesk" alt="Revit API 2024">
  <img src="https://img.shields.io/badge/Framework-.NET%204.8-512BD4?style=for-the-badge&logo=dotnet" alt=".NET Framework 4.8">
  <img src="https://img.shields.io/badge/Language-C%23-239120?style=for-the-badge&logo=c-sharp" alt="C#">
  <img src="https://img.shields.io/badge/UI-WPF-5C2D91?style=for-the-badge" alt="WPF">
  <img src="https://img.shields.io/badge/AI-Gemini-4285F4?style=for-the-badge&logo=google" alt="Gemini API">
</p>

---

## 💡 ภาพรวม (Overview)

**Revit AI Assistant** คือปลั๊กอินต้นแบบ (Proof of Concept) สำหรับทดสอบแนวคิดว่า AI สามารถเข้ามาเป็นผู้ช่วยทำงานใน Revit ได้จริงหรือไม่

ผู้ใช้สามารถพิมพ์คำสั่งด้วยภาษาปกติ เช่น

- "ถอดปริมาณผนังทั้งหมด แยกตาม Type"
- "ประตูในโปรเจคนี้มีกี่บาน"
- "อ่านค่า Parameter ของวัตถุที่เลือก"
- "เปลี่ยนค่า Mark ของ Element นี้เป็น W-01"

จากนั้น AI จะช่วยตีความคำสั่ง เลือกเครื่องมือที่เหมาะสม และให้ Add-in ไปอ่านหรือสั่งงานกับ Revit API ตามขอบเขตที่กำหนดไว้

> ⚠️ โปรเจกต์นี้ยังเป็น **Proof of Concept** ไม่ใช่ production tool เต็มรูปแบบ ควรทดสอบกับไฟล์ตัวอย่างหรือไฟล์ที่สำรองไว้ก่อนใช้งานกับโมเดลจริง

---

## ✨ ฟีเจอร์หลัก (Key Features)

- 💬 **คุยกับ AI ภายใน Revit:** ใช้หน้าต่าง WPF แบบ Modeless เพื่อถามตอบกับ Gemini API
- 🧠 **เข้าใจ Context ของ Revit:** ส่งข้อมูล Active Document, Active View และ Selection ปัจจุบันให้ AI ใช้ประกอบการตอบ
- 🔎 **ค้นหาและนับ Element:** ใช้ `RevitQueryElements` เพื่อนับจำนวนวัตถุ เช่น Walls, Doors, Windows
- 📋 **อ่านค่า Parameter:** ใช้ `RevitGetElementData` เพื่อดูค่าพารามิเตอร์ของ Element ที่เลือกหรือ Element ID ที่ระบุ
- 📊 **ถอดปริมาณเป็นตาราง:** ใช้ `RevitQuantityTakeoff` เพื่อสรุปปริมาณแบบตาราง พร้อมหน่วยสำหรับงานไทย
  - จำนวน = `ชิ้น`
  - ความยาว = `ม.`
  - พื้นที่ = `ตร.ม.`
  - ปริมาตร = `ลบ.ม.`
- 🧱 **แยกปริมาณราย Type หรือรายชิ้น:** รองรับการ Group ตาม Family, Type, Level, ElementId หรือ Parameter
- 🛡️ **แก้โมเดลแบบมี Guardrails:** การแก้ Parameter ต้องให้ผู้ใช้กดยืนยันก่อน commit Transaction
- 🚦 **ExternalEvent Queue:** จัดคิวคำสั่ง Revit API ให้ทำงานทีละงานบน Revit Main Thread ลดโอกาสคำสั่งชนกัน
- 🔐 **จำ API Key แบบเข้ารหัส:** API Key ถูกบันทึกด้วย Windows DPAPI ใน user ปัจจุบัน ไม่ hardcode ลง source code
- 🧾 **Export Chat:** สามารถบันทึกประวัติแชทเป็นไฟล์ `.txt`

---

## 🧭 Flow การทำงาน (How It Works)

```text
User พิมพ์คำสั่ง
      ↓
WPF Chat UI รับคำสั่งและแนบ Revit Context
      ↓
Gemini API วิเคราะห์คำสั่ง
      ↓
ถ้าต้องใช้ข้อมูลโมเดล Gemini จะส่ง Function Call กลับมา
      ↓
Add-in เลือก Tool ที่ตรงกับคำสั่ง
      ↓
ExternalEvent Queue ส่งงานเข้า Revit Main Thread
      ↓
Revit API อ่านหรือแก้ข้อมูลในโมเดล
      ↓
ส่งผลลัพธ์แบบ Structured Result กลับให้ Gemini
      ↓
Gemini สรุปผลเป็นตารางหรือข้อความให้ผู้ใช้
```

ตัวอย่าง Function Call ที่ AI อาจสร้าง:

```json
{
  "name": "RevitQuantityTakeoff",
  "args": {
    "category": "Walls",
    "scope": "Project",
    "group_by": ["Family", "Type"],
    "quantity_mode": "Area",
    "max_rows": 50
  }
}
```

ผลลัพธ์จะถูกส่งกลับในรูปแบบที่มีโครงสร้าง เช่น:

```json
{
  "columns": ["Family", "Type", "Count (ชิ้น)", "Area (ตร.ม.)"],
  "rows": [
    {
      "Family": "Walls",
      "Type": "W20B Concrete Wall",
      "Count (ชิ้น)": 11,
      "Area (ตร.ม.)": 711.20
    }
  ],
  "unit_system": "Metric for Thailand"
}
```

---

## 🧰 Tools ที่ AI เรียกใช้งานได้

| Tool | หน้าที่ | ตัวอย่างคำสั่ง | ความเสี่ยง |
|---|---|---|---|
| `RevitQueryElements` | ค้นหาและนับ Element | "มีประตูกี่บาน" | Read-only |
| `RevitGetElementData` | อ่าน Parameter ของ Element | "อ่านค่า Fire Rating ของประตูที่เลือก" | Read-only |
| `RevitQuantityTakeoff` | ถอดปริมาณเป็นตาราง | "ถอดปริมาณผนัง แยกตาม Type" | Read-only |
| `RevitUpdateElement` | ขอแก้ค่า Instance Parameter | "เปลี่ยน Mark เป็น W-01" | ต้องยืนยันก่อน |

---

## 🛡️ ระบบความปลอดภัย (Safety Guardrails)

- ✅ AI ไม่ได้แก้โมเดลโดยตรง ต้องผ่าน Add-in และ Revit API เท่านั้น
- ✅ การแก้ไขโมเดลต้องมีหน้าต่างยืนยันจากผู้ใช้ก่อนเสมอ
- ✅ ปัจจุบันอนุญาตเฉพาะ Instance Parameter สำหรับการแก้ไข
- ✅ บล็อก Type Parameter ใน PoC เพื่อลดความเสี่ยงกระทบ Element หลายชิ้นพร้อมกัน
- ✅ ถ้าแก้ไขไม่สำเร็จ ระบบสามารถ rollback Transaction ได้
- ✅ จำกัดจำนวน Tool Call ต่อข้อความเพื่อป้องกัน loop
- ✅ จำกัด Chat History เพื่อลดปัญหา Token บวม
- ✅ API Key ไม่ถูกฝังไว้ใน source code

---

## 🔢 การจัดการ Token และ API Request

การเรียก Gemini API จะส่งข้อมูลหลายส่วนไปพร้อมกัน:

- ข้อความล่าสุดจากผู้ใช้
- System Instruction เช่น กฎด้านความปลอดภัยและกฎเรื่องหน่วย
- Chat History ล่าสุด
- Tool Schemas หรือรายการเครื่องมือที่ AI เรียกได้
- Function Response หรือผลลัพธ์จาก Revit ที่ส่งกลับไปให้ AI สรุป

เนื่องจากผลลัพธ์จาก Revit อาจมีขนาดใหญ่ ระบบจึงมีการควบคุม Token เช่น:

- จำกัด Chat History ล่าสุด
- จำกัดจำนวน rows ใน Quantity Takeoff
- จำกัดจำนวน Tool Call ต่อหนึ่งคำถาม
- ส่งผลลัพธ์แบบ structured data แทนข้อความยาวที่ควบคุมยาก

---

## 🛠️ การติดตั้ง (Installation)

> โครงสร้าง `.addin` ปัจจุบันกำหนดให้ DLL อยู่ในโฟลเดอร์ `RevitAiAssistant`

1. สร้างโฟลเดอร์สำหรับ Add-in:

   ```text
   %APPDATA%\Autodesk\Revit\Addins\2024\RevitAiAssistant
   ```

2. คัดลอกไฟล์จากโฟลเดอร์ `Release` ไปไว้ในโฟลเดอร์นี้:

   ```text
   RevitAiAssistant.dll
   Newtonsoft.Json.dll
   ```

3. คัดลอกไฟล์ `RevitAiAssistant.addin` ไปไว้ที่:

   ```text
   %APPDATA%\Autodesk\Revit\Addins\2024
   ```

4. ตรวจสอบให้แน่ใจว่า `<Assembly>` ในไฟล์ `.addin` ชี้ไปที่:

   ```xml
   <Assembly>RevitAiAssistant\RevitAiAssistant.dll</Assembly>
   ```

5. ปิดและเปิด Autodesk Revit ใหม่

6. หาก Revit แสดงหน้าต่างแจ้งเตือน Add-in ให้กด **Always Load**

---

## 🚀 วิธีใช้งาน (How to Use)

1. เปิด Autodesk Revit 2024 และเปิดไฟล์โปรเจกต์
2. ไปที่แท็บ Ribbon: **`MTC AI`**
3. คลิกปุ่ม **`AI Assistant`**
4. กรอก Gemini API Key ครั้งแรก
   - ระบบจะจำแบบเข้ารหัสไว้ใน Windows user นี้
   - รอบถัดไปไม่ต้องกรอกใหม่
5. พิมพ์คำสั่งที่ต้องการ เช่น:
   - `ถอดปริมาณผนังทั้งหมด แยกตาม Type`
   - `ถอดปริมาณผนังแยกแต่ละชิ้น พร้อมพื้นที่ ตร.ม.`
   - `ประตูในโปรเจคมีกี่บาน`
   - `อ่าน Parameter ของวัตถุที่เลือก`
6. อ่านผลลัพธ์ในหน้าต่างแชท
7. หากต้องการล้างบริบท ให้กด **Clear**
8. หากต้องการหยุดการทำงานระหว่างรอ API ให้กด **Stop**

---

## 📄 เอกสาร Flow เพิ่มเติม

โปรเจกต์นี้มีรายงาน HTML แบบไฟล์เดียวที่อธิบาย Flow การทำงานอย่างละเอียด:

```text
RevitAiAssistant_Flow_Report.html
```

ภายในอธิบายเรื่อง:

- Flow ระหว่าง User, AI, API และ Revit
- Function Calling
- Token และ API Request
- Tools แต่ละตัว
- การแปลงหน่วย
- Safety Guardrails
- ข้อจำกัดของ Proof of Concept

---

## ⚠️ ข้อจำกัดปัจจุบัน (Current Limitations)

- ยังเป็น Proof of Concept ไม่ใช่ production release
- UI ยังเป็น WPF window แบบลอย ยังไม่ใช่ Dockable Pane
- ยังไม่มีตาราง DataGrid สำหรับ sort/filter/copy
- ยังไม่ได้ export Quantity Takeoff เป็น Excel/CSV โดยตรง
- ยังไม่มี Result Cache สำหรับอ้างอิงผลลัพธ์เก่าด้วย ID
- Quantity Takeoff ยังควรตรวจเทียบกับ Revit Schedule ก่อนนำไปใช้จริง
- ยังไม่รองรับการสร้าง Geometry ใหม่ เช่น สร้าง Wall หรือวาง Family

---

## 🧑‍💻 ประวัติการพัฒนา (Development Log)

โปรเจกต์นี้มีไฟล์บันทึกการอัปเดตแบบละเอียด:

```text
CODEX_UPDATE_LOG.md
```

ใช้สำหรับติดตามว่ามีการเพิ่มฟีเจอร์ แก้ bug ปรับระบบ API/Token/Units หรือเปลี่ยน guardrails อะไรบ้างระหว่างการพัฒนา

---

*พัฒนาด้วย ❤️ เพื่อทดลองอนาคตของ AI Assistant สำหรับงาน BIM และ Revit*
