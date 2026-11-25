CREATE TABLE IF NOT EXISTS TelegramSubmissionReceipts (
 BotId BIGINT NOT NULL,
 ChatId BIGINT NOT NULL,
 MessageId BIGINT NOT NULL,
 TopicId CHAR(36) NOT NULL UNIQUE,
 SubmissionAddressing TEXT NULL,
 ReadyAttemptId CHAR(36) NULL,
 State VARCHAR(32) NOT NULL DEFAULT 'Pending',
 Diagnostic VARCHAR(48) NULL,
 RetryAt DATETIME(6) NULL,
 ResponseMessageId BIGINT NULL,
 ResponseChatId BIGINT NULL,
 UpdatedAt DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
 PRIMARY KEY (BotId,ChatId,MessageId),
 INDEX IX_SubmissionReceiptPending (BotId,State,RetryAt),
 INDEX IX_SubmissionReceiptReady (BotId,ReadyAttemptId)
) ENGINE=InnoDB;
