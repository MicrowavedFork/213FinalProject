# Wonderful Company — Lawn Service Management System (LSMS)

An ASP.NET Core **Blazor Web Application** (`.NET 10`, Interactive Server) with **Entity Framework Core + SQLite**, **AES-256-GCM PII encryption**, **BCrypt (cost 12) password hashing**, **OpenAPI 3.x REST APIs**, and **xUnit automated tests**, built from the CSCI 213 Final Project documentation (`Final Project 2026.docx`, `Lawn_Service_Management_System_SRS_Dec_05.pdf`, and `CSCI213 - User Stories.docx`).

---

## Quick Start

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Run the Application
```powershell
dotnet run --project src/WonderfulCompany.Lsms.Web/WonderfulCompany.Lsms.Web.csproj
```
Then open the displayed `https://localhost:...` or `http://localhost:...` URL in your browser.
- On first startup, the app automatically creates `lsms.db` (SQLite), installs database-level immutability triggers for `AuditLogs` and `FinancialTransactions`, and seeds Fargo–Moorhead supported ZIP codes (`58102`, `58103`, `58104`, `58105`, `56560`), seasonal services across all 4 calendar seasons, and demo accounts for all 5 authenticated roles.
- OpenAPI 3.x JSON specification is served at `/openapi/v1.json`.

### Run Automated Tests
```powershell
dotnet test src/WonderfulCompany.Lsms.slnx
```

---

## Seeded Demo Accounts (All Roles)

All demo accounts use password: **`Password123!`** (quick-fill buttons are also available on `/login`):

| Role | Name | Email | Capabilities |
|---|---|---|---|
| **Customer** | Alex Johnson | `customer@example.com` | ZIP `58102` • Book one-time/recurring seasonal services, view own appointments & receipts, self-cancel (>24h), update tokenized card |
| **Customer 2** | Sarah Lindstrom | `sarah.homeowner@example.com` | ZIP `56560` • Has a seeded `CancellationRequested` appointment ready for Manager refund approval demo |
| **Employee** | Jordan Miller | `employee@wonderfulcompany.com` | Verified US work-eligible • View assigned schedule & customer job details, Start/Complete jobs, assist customers (self-booking & unauthorized discounts blocked) |
| **Employee (Trainee)** | Taylor Brooks | `trainee@wonderfulcompany.com` | Intentionally missing bank/routing info to demonstrate UC-06 Alt Flow 2a (flagged & excluded during payroll batch) |
| **Manager** | Eddie Carter | `manager@wonderfulcompany.com` | Set seasonal service pricing & discounts, manage supported ZIPs, assign crews, approve/deny customer refunds, view read-only financial reports |
| **Finance Staff** | AJ Eckroth | `finance@wonderfulcompany.com` | Execute Manager-approved refunds, generate customer invoices, pay company bills, disburse employee payroll + NACHA ACH export, post compensating adjustments on immutable ledger |
| **System Admin** | Max Uchenik | `admin@wonderfulcompany.com` | Create/modify/deactivate user accounts with instant session revocation, govern RBAC roles, filter append-only audit logs, view read-only financial status |

---

## Architecture & SRS Compliance

- **Modular Structure (NFR-M1)**:
  - `Domain/` — Core entities, enums, and calendar season mapping (`Spring` Mar–May, `Summer` Jun–Aug, `Fall` Sep–Nov, `Winter` Dec–Feb).
  - `Security/` — `AesEncryptionService` (AES-256-GCM for PII, residential addresses, DOB, payment tokens, and employee bank/routing numbers; HMAC-SHA256 deterministic hash for unique address validation) and `PasswordHasherService` (BCrypt work factor 12).
  - `Data/` — `LsmsDbContext` (ACID SQLite, EF Core `SaveChanges` immutability guards) + `DatabaseInitializer` (SQLite `BEFORE UPDATE`/`BEFORE DELETE` immutability triggers + seed data).
  - `Integrations/` — Clean adapter interfaces (`IPaymentGateway`, `IAddressValidationService`, `INotificationService`, `IPayrollDisbursementService`) with realistic simulated implementations (`SimulatedPaymentGateway` supporting approve & `tok_decline_` decline tokens + idempotency keys, `LocalZipAddressValidationService`, `DatabaseNotificationService`, `AchPayrollExportService`).
  - `Services/` — `AuditService`, `AuthService`, `CatalogService`, `BookingService`, `FinanceService`, `AdminService`.
  - `Api/` — RESTful JSON endpoints (`/api/...`) enforcing server-side RBAC (returning HTTP `401`/`403` + security audit events on bypass attempts) and documented via OpenAPI 3.x.
  - `Components/` — Responsive WCAG 2.1 AA Blazor UI with role-specific navigation (`UI-01`–`UI-04`).

- **Key Policies & Business Rules Enforced**:
  - **Business Hours**: Mon–Sat, 8:00 AM–5:00 PM (1-hour slots).
  - **PR-01 / BR-05 / BR-06**: Customer age ≥ 18, active supported ZIP code, unique email & unique residential address.
  - **BR-10 / BR-11 / BR-13 / PR-04**: ACID serialized non-overlapping slots, ≥ 7-day spacing between a customer's appointments, calendar season matching for every one-time or recurring occurrence.
  - **PR-03 / OR-01 / NFR-S5**: Explicit 24-hour cancellation & refund policy acknowledgment prior to tokenized payment capture; raw card numbers/CVVs never touch LSMS servers.
  - **PR-05 / US-06**: Customer cancellation strictly >24 hours before start time; no in-place customer modification (cancel & rebook instead).
  - **FR-02 / FR-08 / NFR-S2**: 5 failed login attempts trigger 15-minute lockout; 30-minute sliding session timeout; instant session revocation via `SecurityStamp` validation on deactivation or role change; sole active System Admin deactivation blocked.
  - **BR-34 / DC-04 / INV-07–INV-10**: Strict separation of duties across all 6 roles; append-only `AuditLogs` and immutable completed `FinancialTransactions` enforced in both EF Core and SQLite triggers, with linked compensating `Adjustment` entries.
