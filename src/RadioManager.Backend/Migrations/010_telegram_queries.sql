CREATE TABLE IF NOT EXISTS TelegramQueries (
 BotId BIGINT NOT NULL,
 ChatId BIGINT NOT NULL,
 MessageId BIGINT NOT NULL,
 RequestJson TEXT NOT NULL,
 AnswerText TEXT NULL,
 SnapshotAt DATETIME(6) NULL,
 Delivery VARCHAR(16) NOT NULL DEFAULT 'Pending',
 ResponseMessageId BIGINT NULL,
 ResponseChatId BIGINT NULL,
 Diagnostic VARCHAR(64) NULL,
 RetryAt DATETIME(6) NULL,
 PRIMARY KEY (BotId,ChatId,MessageId),
 CONSTRAINT FK_TelegramQuery_Source FOREIGN KEY (BotId,ChatId,MessageId) REFERENCES TelegramRouting(BotId,ChatId,MessageId)
) ENGINE=InnoDB;
