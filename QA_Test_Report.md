# Quality Assurance & Test Findings Report
**Project:** Wonderful Company — Lawn Service Management System (LSMS)  
**Course:** CSCI 213 Final Project (ASP.NET Core .NET 10 Blazor Web Application)  
**Test Date:** December 11, 2026  
**Build Configuration Verified:** `.NET 10.0` (`Release` & `Debug`)  

---

## 1. Executive Summary

A full QA pass was conducted across the application's domain services, SQLite/EF Core database layer, AES-256/BCrypt security controls, RESTful JSON APIs, RBAC enforcement, and Blazor UI across all six user roles (`Guest`, `Customer`, `Employee`, `Manager`, `Finance Staff`, and `System Admin`).

| Metric | Baseline | Final (Post-Fix) | Status |
|---|---:|---:|---|
| Automated xUnit Tests | 14 / 14 passed | **23 / 23 passed** (0 failed, 0 skipped) | PASS |
| Live Public & API Probes | 7 / 7 (`200 OK`) | **7 / 7 (`200 OK`)** | PASS |
| Live Authenticated Role Routes | 8 / 8 (`200 OK`) | **8 / 8 (`200 OK`)** | PASS |
| Functional & Security Bugs Identified | 8 | **8 fixed & regression-tested** | RESOLVED |
| Transitive NuGet Advisories (`NU1903`) | 2 warnings | 2 documented (see Section 5) | TRACKED |

---

## 2. Bugs Discovered & Fixed

All 8 bugs discovered during code audit and expanded regression/concurrency testing were fixed and verified with automated tests.

### BUG-01 — JSON Circular Reference Crash & Entity Exposure on `POST /api/appointments`
- **Severity:** Critical  
- **Location:** `src/WonderfulCompany.Lsms.Web/Services/BookingService.cs`, `src/WonderfulCompany.Lsms.Web/Program.cs`  
- **Symptom:** Exposed during concurrent HTTP API booking testing (`ConcurrentBooking_TwoCustomersSameSlot_ZeroDoubleBookingRate`). `POST /api/appointments` returned `HTTP 500` with `System.Text.Json.JsonException: A possible object cycle was detected` (`$.Appointments.Customer.CustomerProfile.User...`) because `BookingConfirmationDto` serialized raw EF Core `Appointment` entities whose tracked navigation properties formed a cycle (and risked leaking encrypted PII columns).  
- **Fix:** Replaced raw `List<Appointment>` in `BookingConfirmationDto` with clean, flat `BookedAppointmentSummaryDto` records, and added `ReferenceHandler.IgnoreCycles` in `Program.cs` HTTP JSON options as defense-in-depth.  
- **Verification:** `ConcurrentBooking_TwoCustomersSameSlot_ZeroDoubleBookingRate` now passes cleanly (1 `201 Created`, 1 `400 BadRequest`, 0% double-booking).

### BUG-02 — Duplicate Payroll Disbursement Allowed for Same Pay Period
- **Severity:** High  
- **Location:** `src/WonderfulCompany.Lsms.Web/Services/FinanceService.cs` (`ProcessPayrollBatchAsync`)  
- **Symptom:** Running payroll twice with the same pay period label (e.g., `"Bi-Weekly Jan 2027"`) disbursed duplicate payroll payments to every eligible employee.  
- **Fix:** Added per-employee duplicate-period detection against completed `Payroll` ledger rows; already-paid employees are skipped and flagged, and re-running a fully paid period is rejected with a clear message.  
- **Verification:** `PayrollBatch_BlocksDuplicateDisbursementForSamePayPeriod_BUG01` passes.

### BUG-03 — Missing Payment Transaction Linkage When Refunding Recurring Visits (#2+)
- **Severity:** High  
- **Location:** `src/WonderfulCompany.Lsms.Web/Services/FinanceService.cs` (`ExecuteApprovedRefundAsync`)  
- **Symptom:** Multi-visit recurring bookings record a single captured payment transaction referencing `createdAppointments[0].AppointmentId`. When a customer cancelled visit #2 or #3 and received a Manager-approved refund, `OriginalTransactionId` was `null` and `GatewayReferenceId` fell back to `"gw_original_ref"`.  
- **Fix:** Added fallback lookup across all appointments sharing the same `RecurrenceGroupId` so refunds on any occurrence in a recurring series link cleanly to the original payment transaction and gateway reference.  
- **Verification:** `RecurringBooking_SecondOccurrenceRefund_LinksToOriginalPaymentTransaction_BUG02` passes.

### BUG-04 — Role Promotion Missing `EmployeeProfile` & Staff Creation Accepting `Customer` Role
- **Severity:** High  
- **Location:** `src/WonderfulCompany.Lsms.Web/Services/AdminService.cs` (`CreateStaffUserAsync`, `UpdateUserRoleAsync`)  
- **Symptom:** (a) Calling `CreateStaffUserAsync` with `UserRole.Customer` mistakenly created an `EmployeeProfile` instead of enforcing Customer registration rules (DOB ≥ 18, ZIP boundary, unique address); (b) Promoting a `Customer` to a staff role (`Employee`, `Manager`, `FinanceStaff`, `SystemAdmin`) left `EmployeeProfile == null`, preventing scheduling and payroll onboarding.  
- **Fix:** Rejected `UserRole.Customer` in `CreateStaffUserAsync` and auto-provisioned an unverified `EmployeeProfile` (`UsWorkEligible = false`) when `UpdateUserRoleAsync` promotes an account to a staff role.  
- **Verification:** `AdminRolePromotion_ProvisionsEmployeeProfile_AndRejectsCustomerInStaffCreate_BUG03_BUG04` passes.

### BUG-05 — Missing Admin UI & API Endpoint for Employee Onboarding / Payroll Bank Compliance
- **Severity:** Medium  
- **Location:** `src/WonderfulCompany.Lsms.Web/Components/Pages/Admin/AdminConsole.razor`, `src/WonderfulCompany.Lsms.Web/Api/LsmsApiEndpoints.cs`  
- **Symptom:** Although `AdminService.UpdateEmployeePayrollComplianceAsync` existed and trainee `Taylor Brooks` was flagged in Finance Payroll for missing bank details, System Administrators had no UI control or REST endpoint to complete U.S. work-eligibility and encrypted bank/routing onboarding.  
- **Fix:** Added `PUT /api/admin/employees/{id:guid}/compliance` (`SystemAdmin`-only) and an inline **Payroll** compliance form in `AdminConsole.razor`.  
- **Verification:** `EmployeeComplianceEndpoint_EnforcesSystemAdminOnly_AndUpdatesPayrollStatus` (`FinanceStaff` → `403 Forbidden`, `SystemAdmin` → `200 OK`) and `AdminRolePromotion_ProvisionsEmployeeProfile_AndRejectsCustomerInStaffCreate_BUG03_BUG04` pass.

### BUG-06 — Crew Reassignment on Closed Appointments & Invoicing Rejected Appointments
- **Severity:** Medium  
- **Location:** `src/WonderfulCompany.Lsms.Web/Services/BookingService.cs` (`AssignEmployeeAsync`), `src/WonderfulCompany.Lsms.Web/Services/FinanceService.cs` (`GenerateCustomerInvoiceAsync`)  
- **Symptom:** Managers could reassign employees to already `Completed`, `Cancelled`, or `Refunded` appointments, and Finance Staff could generate invoices for `Rejected` appointments.  
- **Fix:** Restricted `AssignEmployeeAsync` to `Scheduled` or `InProgress` appointments only, and blocked `GenerateCustomerInvoiceAsync` when status is `Rejected`.  
- **Verification:** `AssignEmployee_BlocksClosedAppointments_AndRejectsIneligibleStaff_BUG05` passes.

### BUG-07 — Incomplete Supported ZIP Validation & UTC `DateTimeKind` Normalization
- **Severity:** Medium  
- **Location:** `src/WonderfulCompany.Lsms.Web/Services/CatalogService.cs` (`UpsertSupportedZipAsync`), `src/WonderfulCompany.Lsms.Web/Services/BookingService.cs` (`BookAppointmentAsync`)  
- **Symptom:** `UpsertSupportedZipAsync` accepted empty city names or invalid state strings; `BookAppointmentAsync` treated `DateTimeKind.Utc` payloads as local hours without `.ToLocalTime()` conversion.  
- **Fix:** Enforced non-empty city (`>= 2` chars) and 2-letter alphabetic US state code validation; converted `DateTimeKind.Utc` booking requests to local time prior to business-hour checks.  
- **Verification:** `SupportedZipValidation_RequiresCityAndTwoLetterState_BUG06` passes.

### BUG-08 — Staff Messages Navigation Jump & Default Template Error Pages
- **Severity:** Low  
- **Location:** `src/WonderfulCompany.Lsms.Web/Components/Layout/CustomerHeader.razor`, `NotFound.razor`, `Error.razor`  
- **Symptom:** Staff visiting the public home page were routed to `/notifications` (Customer theme) instead of `/staff/messages` (Operations layout), and `NotFound.razor` / `Error.razor` still rendered unstyled default Blazor template HTML including ASP.NET `"Development Mode"` instructions.  
- **Fix:** Routed staff roles in `CustomerHeader.razor` to `/staff/messages` and replaced `NotFound.razor` and `Error.razor` with clean, unified customer-facing pages without development-environment disclosure text.  
- **Verification:** Live HTTP probe confirmed `/not-found` and `/staff/messages` return `200 OK` with unified layout styling.

---

## 3. Complete Automated xUnit Test Suite (23 / 23 Passed)

| Suite | Test Method | SRS / Rule Coverage | Result |
|---|---|---|---|
| `AuthAndSecurityTests` | `Aes256Encryption_RoundTripsSensitivePiiAndHidesPlaintext` | NFR-S1, BR-35 (AES-256-GCM random nonce) | PASS |
| `AuthAndSecurityTests` | `RegisterCustomer_ValidFargoAdult_SucceedsAndEncryptsPii` | FR-01, UC-01, BR-04, BR-05 | PASS |
| `AuthAndSecurityTests` | `RegisterCustomer_RejectsUnder18_UnsupportedZip_AndDuplicateEmailOrAddress` | PR-01, BR-05, BR-06, INV-03 | PASS |
| `AuthAndSecurityTests` | `Login_LocksAccountAfter5ConsecutiveFailures_For15Minutes` | FR-02, US-03, NFR-S2 | PASS |
| `AuthAndSecurityTests` | `Admin_CannotDeactivateSoleActiveSystemAdmin_AndDeactivationRotatesSecurityStamp` | FR-08, UC-07, US-12 | PASS |
| `BookingAndPolicyTests` | `BookAppointment_EnforcesSeasonMatch_Overlap_OneWeekSpacing_PolicyAck_AndPaymentDecline` | FR-03, BR-10, BR-11, BR-13, PR-03, PR-04, OR-01, INV-04 | PASS |
| `BookingAndPolicyTests` | `CancelAppointment_BlocksWithin24Hours_AndAllowsOver24HoursReleasingSlot` | FR-04, PR-05, INV-05, US-06 | PASS |
| `BookingAndPolicyTests` | `EmployeeRestrictions_BlocksSelfBooking_UnauthorizedDiscounts_AndRefundApprovals` | FR-05, BR-14, BR-15, INV-06 | PASS |
| `FinanceAndImmutabilityTests` | `RefundWorkflow_RequiresManagerApprovalBeforeFinanceExecution_AndProducesImmutableTransaction` | UC-03, BR-25, BR-33, INV-07 | PASS |
| `FinanceAndImmutabilityTests` | `PayrollBatch_DisbursesEligibleStaff_GeneratesAch_AndExcludesMissingBankInfo` | FR-07, UC-06, BR-16, BR-26, PR-02, SW-05 | PASS |
| `FinanceAndImmutabilityTests` | `Immutability_BlocksModifyAndDeleteOnCompletedTransactionsAndAuditLogs_AtEfAndSqliteLayers` | DC-04, BR-34, INV-10, NFR-S4 | PASS |
| `RbacApiIntegrationTests` | `Guest_CanBrowseCatalogAndOpenApi_ButBlockedFromBookingAndProtectedApis` | FR-01, BR-03, INV-01, NFR-M3 | PASS |
| `RbacApiIntegrationTests` | `RoleBoundaries_EnforceAppendixA2Matrix_WithHttp403AndAuditLogging` | FR-02, COM-03, BR-36, INV-02, INV-07–INV-09 | PASS |
| `RbacApiIntegrationTests` | `SystemAdminDeactivation_ImmediatelyRevokesActiveSessionCookie` | FR-08, US-12, NFR-S3 | PASS |
| `RbacApiIntegrationTests` | `EmployeeComplianceEndpoint_EnforcesSystemAdminOnly_AndUpdatesPayrollStatus` | FR-08, PR-02, BR-16, BUG-05 | PASS |
| `EdgeCaseAndRegressionTests` | `PayrollBatch_BlocksDuplicateDisbursementForSamePayPeriod_BUG01` | FR-07, NFR-R2, BUG-02 | PASS |
| `EdgeCaseAndRegressionTests` | `RecurringBooking_SecondOccurrenceRefund_LinksToOriginalPaymentTransaction_BUG02` | BR-12, BR-32, UC-03, BUG-03 | PASS |
| `EdgeCaseAndRegressionTests` | `AdminRolePromotion_ProvisionsEmployeeProfile_AndRejectsCustomerInStaffCreate_BUG03_BUG04` | FR-08, PR-02, BUG-04, BUG-05 | PASS |
| `EdgeCaseAndRegressionTests` | `AssignEmployee_BlocksClosedAppointments_AndRejectsIneligibleStaff_BUG05` | FR-05, FR-06, STD 4.3, BUG-06 | PASS |
| `EdgeCaseAndRegressionTests` | `SupportedZipValidation_RequiresCityAndTwoLetterState_BUG06` | BR-05, OR-02, BUG-07 | PASS |
| `EdgeCaseAndRegressionTests` | `CancelAndRebook_ReleasesSlotAndAllowsImmediateRebookingInSameWeek` | FR-04, US-06 (cancel & rebook) | PASS |
| `EdgeCaseAndRegressionTests` | `ConcurrentBooking_TwoCustomersSameSlot_ZeroDoubleBookingRate` | BR-10, NFR-R2, BUG-01 | PASS |
| `EdgeCaseAndRegressionTests` | `ManagerPricingAndDiscounts_RejectNegativePricesAndOver100PercentDiscounts` | FR-06, BR-21, BR-31 | PASS |

---

## 4. Live Server End-to-End Route Verification (15 / 15 Passed)

| Category | Endpoint / Route | Actor | HTTP Status |
|---|---|---|---:|
| Public UI | `/` | Guest | `200 OK` |
| Public UI | `/login` | Guest | `200 OK` |
| Public UI | `/register` | Guest | `200 OK` |
| Error UI | `/not-found` | Guest | `200 OK` |
| Public API | `/api/catalog` | Guest | `200 OK` |
| Public API | `/api/supported-zips` | Guest | `200 OK` |
| API Docs | `/openapi/v1.json` | Guest | `200 OK` |
| Customer Portal | `/customer/book` | `customer@example.com` | `200 OK` |
| Customer Portal | `/customer/appointments` | `customer@example.com` | `200 OK` |
| Customer Inbox | `/notifications` | `customer@example.com` | `200 OK` |
| Employee Portal | `/employee/schedule` | `employee@wonderfulcompany.com` | `200 OK` |
| Manager Portal | `/manager` | `manager@wonderfulcompany.com` | `200 OK` |
| Finance Portal | `/finance` | `finance@wonderfulcompany.com` | `200 OK` |
| Admin Portal | `/admin` | `admin@wonderfulcompany.com` | `200 OK` |
| Staff Inbox | `/staff/messages` | `admin@wonderfulcompany.com` | `200 OK` |

---

## 5. Security & Dependency Advisories (Non-Blocking Warnings)

During `dotnet build`, NuGet flagged two transitive package advisories (`NU1903`) pulled in by `Microsoft.AspNetCore.OpenApi 10.0.5` and `Microsoft.EntityFrameworkCore.Sqlite 10.0.5`:
1. **`Microsoft.OpenApi 2.0.0`** — GHSA-v5pm-xwqc-g5wc (applies only when parsing untrusted external OpenAPI schemas; LSMS only emits its own OpenAPI spec).
2. **`SQLitePCLRaw.lib.e_sqlite3 2.1.11`** — GHSA-2m69-gcr7-jv3q (bundled SQLite native library; upgrade to newer `10.0.x` patch releases when available or migrate production deployment to PostgreSQL/SQL Server via EF Core provider swap).

---

## 6. How to Reproduce Verification

```powershell
cd "C:\Users\uchen\Downloads\CSCI 213 Final Project"
dotnet test src/WonderfulCompany.Lsms.Tests/WonderfulCompany.Lsms.Tests.csproj -c Release
```
