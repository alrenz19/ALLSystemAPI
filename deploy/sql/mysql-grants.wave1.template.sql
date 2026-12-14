-- APICenter Wave 1: least-privilege grants for the three legacy MySQL 8.0 databases (attendtrack, hr-labor, toyo_recruitment).
-- TEMPLATE, placeholders only. Run by the owner's DBA on the legacy server, NEVER by the API and never by an agent.
-- No DDL, no migrations, no write grant: Wave 1 is read-only. One MySQL user per database.
--
-- Placeholders (fill at run time, never commit real values):
--   <USER_ATTENDTRACK>, <USER_HRLABOR>, <USER_TOYO>      the three account names (one per DB)
--   <APP_HOST>                                            the API server host (one CREATE USER per API server, no '%')
--   <PASSWORD_ATTENDTRACK>, <PASSWORD_HRLABOR>, <PASSWORD_TOYO>   from the secret store, 32+ random characters
--
-- Rules:
--   * Column-level SELECT only, on exactly the columns the entities map (class N, P, S in .claude/DATABASE_SCHEMA.md "Wave 1").
--   * Class G (government IDs) and class X (tokens, signatures, file paths, IP, user agent, password hashes) are never granted.
--     A mapping bug or a stray SELECT * therefore fails with error 1143 instead of leaking them.
--   * No grant on excluded tables (cache, jobs, sessions, logs, *_archive, backups, api_clients, login_otps, ...).
--   * Never: ALL, GRANT OPTION, INSERT, UPDATE, DELETE, CREATE, ALTER, DROP, INDEX, REFERENCES, TRIGGER, EXECUTE, LOCK TABLES, FILE, PROCESS, SUPER.
--   * SELECT ... FOR UPDATE is NOT possible with these grants (needs UPDATE or DELETE). Correct for Wave 1; see the locking plan before enabling writes.
--   * Optional hasFile flag (path columns) is NOT granted. See the commented block at the end of each section; enable only with the owner's OK.
--
-- Verify (read only):   SHOW GRANTS FOR '<USER_...>'@'<APP_HOST>';
-- Roll back (keeps data): DROP USER '<USER_...>'@'<APP_HOST>';

-- =====================================================================================================================
-- 1. attendtrack  (9 resource tables + users for identity lookup = 10 GRANT statements)
-- =====================================================================================================================
CREATE USER IF NOT EXISTS '<USER_ATTENDTRACK>'@'<APP_HOST>' IDENTIFIED BY '<PASSWORD_ATTENDTRACK>'
  REQUIRE SSL
  WITH MAX_USER_CONNECTIONS 30;

GRANT SELECT (`id`,`company`,`department_factory`,`division`,`section`,`group_name`,`area`,`cost_center`,`position`,`status`,`contract_status`,`date_hired`,`regularization_date`,`ast_no`,`employee_id`,`bio_id`,`last_name`,`first_name`,`middle_name`,`suffix`,`company_email`,`created_at`,`updated_at`)
  ON `attendtrack`.`employee_profiles` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

GRANT SELECT (`id`,`user_id`,`attendance_date`,`time_in`,`time_out`,`status`,`late_minutes`,`undertime_minutes`,`shift`,`remarks`,`created_at`,`updated_at`)
  ON `attendtrack`.`attendance_records` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

GRANT SELECT (`id`,`user_id`,`work_date`,`time_in`,`time_out`,`shift_type`,`ot_hours`,`adv_ot_hours`,`rest_day`,`created_at`,`updated_at`)
  ON `attendtrack`.`schedules` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

-- Not granted on request_forms: requested_by_signature, checked_by_signature, approved_by_signature, ip_address, user_agent, last_reminder_at, reminder_count, hr_notified_at
GRANT SELECT (`id`,`form_type`,`status`,`reference`,`request_number`,`shift_type`,`request_type`,`division_section`,`form_department_factory`,`form_group`,`department_factory`,`division`,`section`,`group_name`,`area`,`calendar_type`,`date_filed`,`submitted_at`,`cancelled_at`,`stage_started_at`,`revision_count`,`revision_request`,`revision_changes`,`filed_by`,`requested_by`,`requested_by_signed_at`,`checked_by`,`checked_by_employee_id`,`checked_by_email`,`checked_by_skipped`,`checked_by_decision`,`checked_by_signed_at`,`checked_by_remarks`,`approved_by`,`approved_by_employee_id`,`approved_by_email`,`approved_by_decision`,`approved_by_signed_at`,`approved_by_remarks`,`created_at`,`updated_at`,`deleted_at`)
  ON `attendtrack`.`request_forms` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

-- Not granted on request_form_checkers: signature
GRANT SELECT (`id`,`request_form_id`,`position`,`name`,`employee_id`,`email`,`decision`,`signed_at`,`remarks`,`created_at`,`updated_at`)
  ON `attendtrack`.`request_form_checkers` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

-- Not granted on request_form_items: signature, signed_at, scan_token, scan_verified_at, scan_card_format, scan_strictness, scan_overridden_by, signature_ip, signature_user_agent
GRANT SELECT (`id`,`request_form_id`,`row_index`,`employee_id`,`employee_name`,`date_from`,`date_to`,`reason`,`shift_code`,`duration_from`,`duration_to`,`ot_hours`,`acknowledged`,`created_at`,`updated_at`)
  ON `attendtrack`.`request_form_items` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

-- Not granted on request_form_histories: ip_address
GRANT SELECT (`id`,`request_form_id`,`action`,`description`,`field`,`old_value`,`new_value`,`status_after`,`actor_name`,`actor_role`,`actor_id`,`created_at`,`updated_at`)
  ON `attendtrack`.`request_form_histories` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

GRANT SELECT (`id`,`filed_by`,`batch_reference`,`filename`,`status`,`remarks`,`reviewed_by`,`reviewed_at`,`total_records`,`processed_records`,`created_at`,`updated_at`)
  ON `attendtrack`.`schedule_change_batches` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

GRANT SELECT (`id`,`batch_id`,`user_id`,`work_date`,`new_time_in`,`new_time_out`,`old_time_in`,`old_time_out`,`shift_type`,`change_type`,`ot_hours`,`adv_ot_hours`,`date_range_start`,`date_range_end`,`rest_day`,`item_status`,`error_message`,`created_at`,`updated_at`)
  ON `attendtrack`.`schedule_change_items` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

-- Identity lookup only. Not granted on users: name, email, password, remember_token, email_verified_at, must_change_password, password_changed_at, last_login_at, supervisor_id, created_by, department, section_division, position
GRANT SELECT (`id`,`employee_id`,`is_active`,`role`)
  ON `attendtrack`.`users` TO '<USER_ATTENDTRACK>'@'<APP_HOST>';

-- =====================================================================================================================
-- 2. hr-labor  (19 resource tables + users = 20 GRANT statements). Schema name has a hyphen: always backtick it.
--    Table `group` and columns `group`, `case`, `level`, `position`, `section`, `role` are keywords: always backtick.
-- =====================================================================================================================
CREATE USER IF NOT EXISTS '<USER_HRLABOR>'@'<APP_HOST>' IDENTIFIED BY '<PASSWORD_HRLABOR>'
  REQUIRE SSL
  WITH MAX_USER_CONNECTIONS 30;

-- Not granted on basic_profile (class G): tin_no, sss_no, mid_no, philhealth_no
GRANT SELECT (`id`,`company`,`department_id`,`division_id`,`section_id`,`group_id`,`area_id`,`cost_center_id`,`department_factory`,`division`,`section`,`group`,`area`,`cost_center`,`employee_id`,`ast_no`,`bio_id`,`last_name`,`first_name`,`middle_name`,`suffix`,`nickname`,`maiden_name`,`birth_date`,`age`,`gender`,`place_of_birth`,`nationality`,`expat_local`,`civil_status`,`spouse_name`,`number_of_children`,`mother_name`,`father_name`,`position`,`job_level`,`activity`,`date_hired`,`regularization_date`,`status`,`contract_status`,`end_of_contract`,`remaining_contract_days`,`separation_date`,`length_of_service`,`relatives_in_company`,`referred_by`,`immediate_superior`,`manager_am`,`reports_to`,`head_of_department`,`hrbp`,`hr_admin`,`classification`,`is_section_head`,`is_hr_staff`,`is_hr_payroll`,`updated_at`,`created_at`,`company_email`)
  ON `hr-labor`.`basic_profile` TO '<USER_HRLABOR>'@'<APP_HOST>';

-- contact_details: not granted: date_hired (not in the resource)
GRANT SELECT (`id`,`employee_id`,`last_name`,`first_name`,`middle_name`,`suffix`,`status`,`department_factory`,`division`,`section`,`group`,`area`,`job_title`,`job_level`,`expat_local`,`nationality`,`present_address`,`present_country`,`present_zip_code`,`present_country_code`,`present_area_code`,`landline_no`,`mobile_no`,`alternative_mobile_no`,`personal_email`,`permanent_address`,`permanent_country`,`permanent_zip_code`,`permanent_country_code`,`permanent_area_code`,`permanent_mobile_no`,`company_phone_no`,`company_email`,`site`)
  ON `hr-labor`.`contact_details` TO '<USER_HRLABOR>'@'<APP_HOST>';

GRANT SELECT (`id`,`Name`,`head_employee_id`,`removed`,`created_at`,`updated_at`)
  ON `hr-labor`.`department` TO '<USER_HRLABOR>'@'<APP_HOST>';
GRANT SELECT (`Id`,`name`,`department_id`,`head_employee_id`,`removed`,`created_at`,`updated_at`)
  ON `hr-labor`.`division` TO '<USER_HRLABOR>'@'<APP_HOST>';
GRANT SELECT (`Id`,`name`,`division_id`,`head_employee_id`,`removed`,`created_at`,`updated_at`)
  ON `hr-labor`.`section` TO '<USER_HRLABOR>'@'<APP_HOST>';
GRANT SELECT (`id`,`section_id`,`name`,`head_employee_id`,`removed`,`created_at`,`updated_at`)
  ON `hr-labor`.`group` TO '<USER_HRLABOR>'@'<APP_HOST>';
GRANT SELECT (`id`,`group_id`,`name`,`head_employee_id`,`removed`,`created_at`,`updated_at`)
  ON `hr-labor`.`area` TO '<USER_HRLABOR>'@'<APP_HOST>';
GRANT SELECT (`id`,`area_id`,`code`,`name`,`head_employee_id`,`removed`,`created_at`,`updated_at`)
  ON `hr-labor`.`cost_center` TO '<USER_HRLABOR>'@'<APP_HOST>';

GRANT SELECT (`id`,`article`,`section_no`,`violation_description`,`degree_of_sanctions`,`created_at`)
  ON `hr-labor`.`coc_violations` TO '<USER_HRLABOR>'@'<APP_HOST>';
GRANT SELECT (`id`,`name`)
  ON `hr-labor`.`violations` TO '<USER_HRLABOR>'@'<APP_HOST>';

GRANT SELECT (`id`,`department_factory`,`division`,`section`,`group`,`notedby_1_employee_id`,`notedby_2_employee_id`,`notedby_3_employee_id`,`job_level`,`created_at`,`updated_at`)
  ON `hr-labor`.`noted_by_matrix` TO '<USER_HRLABOR>'@'<APP_HOST>';

GRANT SELECT (`id`,`department`,`division`,`section`,`group`,`nte_prepared_by_name`,`nte_prepared_by_id`,`nte_checked_by_name`,`nte_checked_by_id`,`nte_approved_by1_name`,`nte_approved_by1_id`,`nte_approved_by2_name`,`nte_approved_by2_id`,`nod_prepared_by_name`,`nod_prepared_by_id`,`nod_checked_by_name`,`nod_checked_by_id`,`nod_noted_by1_name`,`nod_noted_by1_id`,`nod_noted_by2_name`,`nod_noted_by2_id`,`nod_noted_by3_name`,`nod_noted_by3_id`,`nod_noted_by4_name`,`nod_noted_by4_id`,`nod_approved_by1_name`,`nod_approved_by1_id`,`nod_approved_by2_name`,`nod_approved_by2_id`,`created_at`,`updated_at`)
  ON `hr-labor`.`signatory_list` TO '<USER_HRLABOR>'@'<APP_HOST>';

-- Not granted on approvals: file_path, pdf_path, explanation_filepath (class X)
GRANT SELECT (`id`,`case`,`case_number`,`username`,`prepared_by_username`,`assignee`,`level`,`level_indicator`,`status`,`nte_regarding`,`nte_message`,`reject_reason`,`receiver_signature`,`employee_signed`,`conducted_by_signed`,`received_date`,`nod_regarding`,`nod_message`,`violation_details`,`created_at`,`updated_at`)
  ON `hr-labor`.`approvals` TO '<USER_HRLABOR>'@'<APP_HOST>';

GRANT SELECT (`id`,`employee_id`,`date_committed`,`degree_of_violation`,`no_of_commission`,`description_of_violation`,`penalty`,`suspension_dates`,`status`)
  ON `hr-labor`.`disciplinary_report` TO '<USER_HRLABOR>'@'<APP_HOST>';

-- Not granted on disciplinary_report_approvals: signature_data
GRANT SELECT (`id`,`disciplinary_report_id`,`approver_id`,`approver_role`,`level_order`,`status`,`approved_at`,`remarks`,`created_at`,`updated_at`)
  ON `hr-labor`.`disciplinary_report_approvals` TO '<USER_HRLABOR>'@'<APP_HOST>';

-- Not granted on disciplinary_cases: file_path, original_filename
GRANT SELECT (`id`,`case_number`,`employee_id`,`violation_id`,`violation_description_original`,`article`,`section_no`,`degree_of_sanction`,`file_size`,`uploaded_by`,`uploaded_at`,`updated_at`,`created_at`)
  ON `hr-labor`.`disciplinary_cases` TO '<USER_HRLABOR>'@'<APP_HOST>';

-- Not granted on violation_cases: document_path, original_filename
GRANT SELECT (`id`,`case_number`,`employee_id`,`violation_id`,`article`,`section`,`degree_of_sanction`,`uploaded_by`,`status`,`remarks`,`created_at`,`updated_at`)
  ON `hr-labor`.`violation_cases` TO '<USER_HRLABOR>'@'<APP_HOST>';

-- Not granted on warning_uploads: file_path
GRANT SELECT (`id`,`case_number`,`username`,`uploader`,`created_at`,`updated_at`)
  ON `hr-labor`.`warning_uploads` TO '<USER_HRLABOR>'@'<APP_HOST>';

GRANT SELECT (`id`,`case_number`,`action`,`description`,`performed_by`,`role`,`notes`,`created_at`)
  ON `hr-labor`.`case_activities` TO '<USER_HRLABOR>'@'<APP_HOST>';

-- Identity lookup only. Not granted on users: fullname, email, password, email_verified_at, position, section, division, department_factory, violation, created_at, updated_at
GRANT SELECT (`id`,`employee_id`,`username`,`role`,`removed`)
  ON `hr-labor`.`users` TO '<USER_HRLABOR>'@'<APP_HOST>';

-- =====================================================================================================================
-- 3. toyo_recruitment  (26 resource tables + 2 token tables (non-secret columns) + users = 29 GRANT statements)
--    Deferred (14 applicant-data tables), excluded (32) and *_archive tables get NO grant.
-- =====================================================================================================================
CREATE USER IF NOT EXISTS '<USER_TOYO>'@'<APP_HOST>' IDENTIFIED BY '<PASSWORD_TOYO>'
  REQUIRE SSL
  WITH MAX_USER_CONNECTIONS 30;

GRANT SELECT (`id`,`name`,`highest_order`,`created_at`,`updated_at`,`removed`)
  ON `toyo_recruitment`.`academic_level` TO '<USER_TOYO>'@'<APP_HOST>';
GRANT SELECT (`id`,`name`,`created_at`,`updated_at`,`removed`)
  ON `toyo_recruitment`.`job_information_source` TO '<USER_TOYO>'@'<APP_HOST>';
GRANT SELECT (`id`,`title`,`location`,`type`,`department`,`created_at`,`updated_at`)
  ON `toyo_recruitment`.`positions` TO '<USER_TOYO>'@'<APP_HOST>';
GRANT SELECT (`id`,`stage_name`,`stage_order`,`created_at`,`updated_at`,`removed`)
  ON `toyo_recruitment`.`recruitment_stages` TO '<USER_TOYO>'@'<APP_HOST>';
GRANT SELECT (`id`,`name`,`removed`,`created_at`,`updated_at`)
  ON `toyo_recruitment`.`roles` TO '<USER_TOYO>'@'<APP_HOST>';
GRANT SELECT (`id`,`holiday_date`,`description`,`created_at`,`updated_at`)
  ON `toyo_recruitment`.`personnel_holidays` TO '<USER_TOYO>'@'<APP_HOST>';
GRANT SELECT (`id`,`title`,`description`,`time_allocated`,`time_unit`,`created_by_user_id`,`created_at`,`updated_at`,`removed`)
  ON `toyo_recruitment`.`assessments` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on hr_staff: signature, profile_picture
GRANT SELECT (`id`,`user_id`,`full_name`,`department`,`position`,`contact_email`,`created_at`,`updated_at`,`removed`,`job_offer_role`,`may_sign_for_president`)
  ON `toyo_recruitment`.`hr_staff` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on applicants: signature, profile_picture, excel_file_path, pdf_file_path
GRANT SELECT (`id`,`user_id`,`full_name`,`email`,`phone`,`created_at`,`uploaded_at`,`updated_at`,`birth_date`,`place_of_birth`,`civil_status`,`job_info_id`,`job_sources_others`,`position_desired`,`present_address`,`pre_zip_code`,`provincial_address`,`pro_zip_code`,`religion`,`age`,`sex`,`marital_status`,`nationality`,`desired_salary`,`start_asap`,`in_active`,`removed`)
  ON `toyo_recruitment`.`applicants` TO '<USER_TOYO>'@'<APP_HOST>';

GRANT SELECT (`id`,`applicant_id`,`current_stage_id`,`updated_by_user_id`,`note`,`comments`,`platforms`,`schedule_date`,`updated_at`,`created_at`,`removed`)
  ON `toyo_recruitment`.`applicant_pipeline` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on applicant_pipeline_score: rating_sheet_path, rating_sheet_path_pdf
GRANT SELECT (`id`,`applicant_pipeline_id`,`interviewer_id`,`raw_score`,`overall_score`,`score_details`,`comments`,`decision`,`type`,`removed`,`created_at`,`updated_at`)
  ON `toyo_recruitment`.`applicant_pipeline_score` TO '<USER_TOYO>'@'<APP_HOST>';

GRANT SELECT (`id`,`applicant_id`,`assessment_id`,`assigned_by`,`created_at`,`updated_at`,`status`,`removed`,`started_at`)
  ON `toyo_recruitment`.`applicant_assessments` TO '<USER_TOYO>'@'<APP_HOST>';
GRANT SELECT (`id`,`applicant_id`,`assessment_id`,`score`,`status`,`reviewed_by_user_id`,`reviewed_at`,`removed`,`created_at`,`updated_at`)
  ON `toyo_recruitment`.`assessment_results` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on applicant_stage_skips: closed_items
GRANT SELECT (`id`,`applicant_id`,`applicant_pipeline_id`,`from_stage_id`,`to_stage_id`,`direction`,`reason`,`effective_date`,`skipped_by_user_id`,`created_at`,`updated_at`,`removed`)
  ON `toyo_recruitment`.`applicant_stage_skips` TO '<USER_TOYO>'@'<APP_HOST>';

GRANT SELECT (`id`,`applicant_pipeline_id`,`name`,`user_id`,`list_order`,`panel_role`,`status`,`created_at`,`updated_at`,`removed`)
  ON `toyo_recruitment`.`participants` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on endorsements: meeting_link, batch_token
GRANT SELECT (`id`,`applicant_pipeline_id`,`applicant_id`,`hr_endorsed_by`,`proposed_date`,`proposed_time`,`mode`,`status`,`hr_endorsed_at`,`created_at`,`updated_at`,`removed`,`skip_id`)
  ON `toyo_recruitment`.`endorsements` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on endorsement_responses: batch_token
GRANT SELECT (`id`,`endorsement_id`,`interviewer_id`,`participant_id`,`participant_name`,`participant_email`,`list_order`,`panel_role`,`response`,`proposed_date`,`proposed_time`,`comments`,`result`,`result_comments`,`result_at`,`responded_at`,`created_at`,`updated_at`,`removed`,`skip_id`)
  ON `toyo_recruitment`.`endorsement_responses` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on personnel_requests: requester_token, legacy_public_access, user_id, requested_by_signatories, revision_baseline, revised_fields,
--   hr_acknowledged_by, hr_acknowledged_signature, hr_hire_batches, hr_processed_by, hr_completed_by
GRANT SELECT (`id`,`requester_employee_id`,`requester_name`,`requester_email`,`requester_position`,`requester_division`,`requester_section`,`requisition_control_no`,`series_number`,`version`,`control_no_issued_at`,`status`,`submitted_at`,`factory_type`,`device_factory`,`medical_factory`,`date_requested`,`division`,`job_title`,`section`,`group_area`,`no_of_personnel`,`nature_of_request`,`anticipated_start_date`,`other_attributes`,`reasons`,`job_qualifications`,`educational_requirement`,`work_experience`,`knowledge_skills_competencies`,`job_description`,`requested_by_supervisor`,`requested_by_supervisor_id`,`requested_by_supervisor_email`,`requested_by_division_manager`,`requested_by_division_manager_id`,`requested_by_division_manager_email`,`requested_by_factory_manager`,`requested_by_factory_manager_id`,`requested_by_factory_manager_email`,`noted_by_hr_supervisor`,`noted_by_assistant_division_manager`,`noted_by_admin_manager`,`approved_by_vp`,`approved_by_president`,`current_approval_step`,`approval_completed_at`,`hr_acknowledged_at`,`hr_acknowledged_by_name`,`hr_actual_hires`,`hr_date_hired`,`hr_remarks`,`hr_processed_by_name`,`hr_processed_at`,`hr_completed_at`,`hr_completed_by_name`,`funnel_job_level`,`funnel_role_type`,`funnel_hire_details`,`funnel_analysis`,`funnel_updated_by_name`,`funnel_updated_at`,`created_at`,`updated_at`,`is_test`)
  ON `toyo_recruitment`.`personnel_requests` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on personnel_request_attachments: stored_path
GRANT SELECT (`id`,`personnel_request_id`,`original_name`,`mime_type`,`size_bytes`,`uploaded_by_name`,`created_at`,`updated_at`)
  ON `toyo_recruitment`.`personnel_request_attachments` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on employee_transfers: requester_token, legacy_public_access, user_id, transfer_signatories, hr_received_signature, hr_received_by, hr_supervisor_checked_by, hr_asst_manager_checked_by, hr_completed_by
GRANT SELECT (`id`,`requester_employee_id`,`requester_name`,`requester_email`,`requester_position`,`requester_division`,`requester_section`,`transfer_control_no`,`series_number`,`version`,`control_no_issued_at`,`status`,`submitted_at`,`date_requested`,`transfer_type`,`reasons`,`reason_other`,`transfer_details`,`affects_org_chart`,`effective_date`,`from_department_factory`,`to_department_factory`,`endorsed_by_section_head`,`endorsed_by_section_head_id`,`endorsed_by_section_head_email`,`endorsed_by_division_manager`,`endorsed_by_division_manager_id`,`endorsed_by_division_manager_email`,`accepted_by_section_head`,`accepted_by_section_head_id`,`accepted_by_section_head_email`,`accepted_by_division_manager`,`accepted_by_division_manager_id`,`accepted_by_division_manager_email`,`approved_by_manager`,`approved_by_manager_id`,`approved_by_manager_email`,`approved_by_admin_manager`,`approved_by_admin_manager_id`,`approved_by_admin_manager_email`,`confirmed_by_vp`,`approved_by_president`,`current_approval_step`,`approval_completed_at`,`hr_received_at`,`hr_received_by_name`,`hr_supervisor_checked_at`,`hr_supervisor_checked_by_name`,`hr_remarks`,`hr_completed_at`,`hr_completed_by_name`,`hr_asst_manager_checked_at`,`hr_asst_manager_checked_by_name`,`created_at`,`updated_at`,`is_test`)
  ON `toyo_recruitment`.`employee_transfers` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on employee_transfer_employees: acknowledgement_signature
GRANT SELECT (`id`,`employee_transfer_id`,`line_no`,`employee_id`,`full_name`,`gender`,`job_position`,`employment_status`,`from_division`,`from_section`,`from_group`,`from_area`,`to_division`,`to_section`,`to_group`,`to_area`,`acknowledged_at`,`acknowledged_name`,`acknowledged_recorded_by_name`,`created_at`,`updated_at`)
  ON `toyo_recruitment`.`employee_transfer_employees` TO '<USER_TOYO>'@'<APP_HOST>';

GRANT SELECT (`id`,`source`,`employee_transfer_id`,`employee_transfer_employee_id`,`record_control_no`,`employee_id`,`last_name`,`first_name`,`middle_initial`,`suffix`,`position`,`employment_status`,`gender`,`factory`,`from_factory`,`from_division`,`from_section`,`from_group`,`from_area`,`to_factory`,`to_division`,`to_section`,`to_group`,`to_area`,`transfer_type`,`reason`,`effective_date`,`hris_updated_on`,`job_description_status`,`month_transferred`,`updated_by_name`,`created_at`,`updated_at`,`is_test`)
  ON `toyo_recruitment`.`employee_transfer_monitoring_rows` TO '<USER_TOYO>'@'<APP_HOST>';

GRANT SELECT (`id`,`applicant_pipeline_id`,`list_order`,`admin_id`,`status`,`removed`,`created_at`,`updated_at`)
  ON `toyo_recruitment`.`disposition` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on disposition_approvers: token
GRANT SELECT (`id`,`disposition_id`,`user_id`,`email`,`role`,`role_order`,`status`,`remarks`,`approved_at`,`rejected_at`,`created_at`,`updated_at`,`removed`,`skip_id`,`signed_by_user_id`,`signed_on_behalf`)
  ON `toyo_recruitment`.`disposition_approvers` TO '<USER_TOYO>'@'<APP_HOST>';

GRANT SELECT (`id`,`applicant_id`,`date_hired`,`div_section`,`position`,`basic_wage`,`salary_basis`,`allowances`,`allowance_type`,`total_wage`,`status`,`current_approval_order`,`created_at`,`updated_at`,`removed`,`skip_id`)
  ON `toyo_recruitment`.`final_dispositions` TO '<USER_TOYO>'@'<APP_HOST>';

-- Not granted on job_offers: signature_path, pdf_path, accepted_at, declined_at, applicant_notified_at
GRANT SELECT (`id`,`hr_id`,`applicant_id`,`position`,`offer_details`,`status`,`approved_by_user_id`,`management_id`,`fm_id`,`mngt_approved_at`,`fm_approved_at`,`approved_at`,`declined_reason`,`document_type`,`created_at`,`updated_at`,`removed`,`skip_id`,`review_by_id`,`reviewed_at`)
  ON `toyo_recruitment`.`job_offers` TO '<USER_TOYO>'@'<APP_HOST>';

-- Approver identity for the inbox. NOT resources. Not granted: token, signature_data, decision_comment, approver_name, signed_by_name, public_access, sent_at, reminders, decided_at, auto_applied
GRANT SELECT (`id`,`personnel_request_id`,`step`,`approver_type`,`approver_employee_id`,`approver_email`,`signed_by_employee_id`,`status`,`expires_at`)
  ON `toyo_recruitment`.`personnel_approval_tokens` TO '<USER_TOYO>'@'<APP_HOST>';
GRANT SELECT (`id`,`employee_transfer_id`,`step`,`approver_type`,`approver_employee_id`,`approver_email`,`signed_by_employee_id`,`status`,`expires_at`)
  ON `toyo_recruitment`.`employee_transfer_approval_tokens` TO '<USER_TOYO>'@'<APP_HOST>';

-- Identity lookup only. Not granted on users: user_email, password_hash, remember_token, email_verified_at, accept_privacy_policy, has_provide_form, created_at, updated_at
GRANT SELECT (`id`,`role_id`,`company_id`,`removed`)
  ON `toyo_recruitment`.`users` TO '<USER_TOYO>'@'<APP_HOST>';

-- =====================================================================================================================
-- OPTIONAL, OFF BY DEFAULT: "hasFile" flags need the path columns (class X). Granting them lets a mapping bug read file paths.
-- Enable only after the owner approves (open question 4 in .claude/reports/wave1-step3.md), and keep the entity free of the path property
-- by projecting the flag in SQL, never by mapping the column.
-- =====================================================================================================================
-- GRANT SELECT (`file_path`,`pdf_path`,`explanation_filepath`) ON `hr-labor`.`approvals`        TO '<USER_HRLABOR>'@'<APP_HOST>';
-- GRANT SELECT (`file_path`)                                  ON `hr-labor`.`disciplinary_cases` TO '<USER_HRLABOR>'@'<APP_HOST>';
-- GRANT SELECT (`document_path`)                              ON `hr-labor`.`violation_cases`    TO '<USER_HRLABOR>'@'<APP_HOST>';
-- GRANT SELECT (`file_path`)                                  ON `hr-labor`.`warning_uploads`    TO '<USER_HRLABOR>'@'<APP_HOST>';
-- GRANT SELECT (`stored_path`)                                ON `toyo_recruitment`.`personnel_request_attachments` TO '<USER_TOYO>'@'<APP_HOST>';
-- GRANT SELECT (`signature_path`,`pdf_path`)                  ON `toyo_recruitment`.`job_offers` TO '<USER_TOYO>'@'<APP_HOST>';
