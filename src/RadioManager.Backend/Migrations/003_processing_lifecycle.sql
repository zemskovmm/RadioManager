CREATE TABLE IF NOT EXISTS ProcessingWork (
 TopicId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin PRIMARY KEY,
 AttemptId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 AttemptNumber BIGINT NOT NULL DEFAULT 0,
 LeaseUntil DATETIME(6) NULL,
 RetryAt DATETIME(6) NULL,
 FailureCount BIGINT NOT NULL DEFAULT 0,
 Stage VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'Waiting',
 ErrorCode VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL,
 UpdatedAt DATETIME(6) NOT NULL,
 CONSTRAINT FK_Processing_Topic FOREIGN KEY (TopicId) REFERENCES Topics(Id),
 CONSTRAINT CK_Processing_Lease CHECK ((AttemptId IS NULL AND LeaseUntil IS NULL) OR (AttemptId IS NOT NULL AND LeaseUntil IS NOT NULL)),
 CONSTRAINT CK_Processing_Counts CHECK (AttemptNumber >= 0 AND FailureCount >= 0)
) ENGINE=InnoDB;
