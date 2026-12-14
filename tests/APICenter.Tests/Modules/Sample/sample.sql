-- Test-only schema for the Sample module. Loaded into a throwaway database apic_test_sample_<guid> by the test fixture.
-- Mirrors the legacy patterns: InnoDB, DATETIME updated_at (1 s), soft delete column, a limited quantity, an approval table.
CREATE TABLE sample_items (
  id INT AUTO_INCREMENT PRIMARY KEY,
  name VARCHAR(100) NOT NULL,
  remaining_quantity INT NOT NULL DEFAULT 0,
  updated_at DATETIME NOT NULL,
  deleted_at DATETIME NULL
) ENGINE=InnoDB;

CREATE TABLE sample_requests (
  id INT AUTO_INCREMENT PRIMARY KEY,
  type VARCHAR(32) NOT NULL,
  title VARCHAR(100) NOT NULL,
  requester_id VARCHAR(64) NOT NULL,
  amount DECIMAL(12,2) NULL,
  status VARCHAR(16) NOT NULL DEFAULT 'pending',
  decided_by VARCHAR(64) NULL,
  submitted_at DATETIME NOT NULL,
  updated_at DATETIME NOT NULL
) ENGINE=InnoDB;
