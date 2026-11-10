CREATE TABLE IF NOT EXISTS TelegramRoutingMedia (
 BotId BIGINT NOT NULL, ChatId BIGINT NOT NULL, MessageId BIGINT NOT NULL,
 SourceHash CHAR(64) NOT NULL, CapabilityIdentity CHAR(64) NULL,
 Originals LONGBLOB NULL, Interpretation MEDIUMTEXT NULL,
 WorkState VARCHAR(20) NOT NULL DEFAULT 'Staged',
 CreatedAt DATETIME(6) NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
 PRIMARY KEY (BotId,ChatId,MessageId), INDEX IX_RoutingMedia_Cleanup (CreatedAt)
) ENGINE=InnoDB;
