CREATE TABLE IF NOT EXISTS ProcessingCompletions (
 AttemptId CHAR(36) NOT NULL PRIMARY KEY,
 TopicId CHAR(36) NOT NULL,
 SourceUniqueId VARCHAR(512) COLLATE utf8mb4_0900_bin NULL,
 Title TEXT NULL,
 FinalFolder VARCHAR(32) NOT NULL,
 CompletedAt DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
 INDEX IX_CompletionSource (SourceUniqueId)
) ENGINE=InnoDB;
CREATE TABLE IF NOT EXISTS TelegramOrigins (
 SourceUniqueId VARCHAR(512) COLLATE utf8mb4_0900_bin NOT NULL PRIMARY KEY,
 BotId BIGINT NOT NULL,
 ChatId BIGINT NOT NULL,
 MessageId BIGINT NOT NULL,
 SenderId BIGINT NOT NULL,
 InternalUser VARCHAR(128) NOT NULL
) ENGINE=InnoDB;
CREATE TABLE IF NOT EXISTS TelegramCompletionDelivery (
 AttemptId CHAR(36) NOT NULL PRIMARY KEY,
 BotId BIGINT NOT NULL,
 State VARCHAR(32) NOT NULL DEFAULT 'Pending',
 Diagnostic VARCHAR(48) NULL,
 RetryAt DATETIME(6) NULL,
 ResponseMessageId BIGINT NULL,
 ResponseChatId BIGINT NULL,
 UpdatedAt DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
 INDEX IX_NotificationPending (BotId,State,RetryAt)
) ENGINE=InnoDB;
CREATE TABLE IF NOT EXISTS TelegramNotificationState (
 BotId BIGINT NOT NULL PRIMARY KEY,
 NotBefore DATETIME(6) NULL
) ENGINE=InnoDB;
INSERT IGNORE INTO TelegramOrigins (SourceUniqueId,BotId,ChatId,MessageId,SenderId,InternalUser)
 SELECT CONCAT('telegram:',JSON_UNQUOTE(JSON_EXTRACT(Payload,'$.message.chat.id')),':',JSON_UNQUOTE(JSON_EXTRACT(Payload,'$.message.message_id'))),
 BotId,JSON_UNQUOTE(JSON_EXTRACT(Payload,'$.message.chat.id')),JSON_UNQUOTE(JSON_EXTRACT(Payload,'$.message.message_id')),
 JSON_UNQUOTE(JSON_EXTRACT(Payload,'$.message.from.id')),InternalUser
 FROM TelegramUpdates WHERE Outcome='persisted' AND InternalUser IS NOT NULL AND TopicId IS NOT NULL;
