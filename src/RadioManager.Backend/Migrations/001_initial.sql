CREATE TABLE IF NOT EXISTS Topics (
 Id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin PRIMARY KEY,
 OriginalContent LONGTEXT NOT NULL,
 Title TEXT NULL,
 FinalContent LONGTEXT NOT NULL,
 Source TEXT NOT NULL,
 SourceUniqueId VARCHAR(512) COLLATE utf8mb4_0900_bin NULL,
 Revision BIGINT NOT NULL DEFAULT 1,
 CONSTRAINT CK_Topics_SourceUniqueId CHECK (SourceUniqueId IS NULL OR CHAR_LENGTH(SourceUniqueId) > 0),
 UNIQUE KEY UX_Topics_SourceUniqueId (SourceUniqueId)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
CREATE TABLE IF NOT EXISTS Episodes (
 Id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin PRIMARY KEY,
 BroadcastDate DATE NULL,
 Theme TEXT NULL,
 Aired BOOLEAN NOT NULL DEFAULT FALSE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
CREATE TABLE IF NOT EXISTS TopicLocations (
 TopicId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin PRIMARY KEY,
 Folder VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL,
 EpisodeId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 EpisodeOrder BIGINT NULL,
 CONSTRAINT FK_Locations_Topic FOREIGN KEY (TopicId) REFERENCES Topics(Id),
 CONSTRAINT FK_Locations_Episode FOREIGN KEY (EpisodeId) REFERENCES Episodes(Id),
 CONSTRAINT CK_Location CHECK (
  (Folder IS NOT NULL AND Folder IN ('Raw Input','AI Processing','Inbox','Review','Duplicates','Parsing Errors') AND EpisodeId IS NULL AND EpisodeOrder IS NULL)
  OR (Folder IS NULL AND EpisodeId IS NOT NULL AND EpisodeOrder IS NOT NULL AND EpisodeOrder >= 0)
 ),
 UNIQUE KEY UX_Episode_Order (EpisodeId, EpisodeOrder)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
CREATE TABLE IF NOT EXISTS TopicAttachments (
 Id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin PRIMARY KEY,
 TopicId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 FileName TEXT NOT NULL,
 MediaType VARCHAR(255) NOT NULL,
 Kind VARCHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 ByteLength BIGINT NOT NULL,
 Sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 CONSTRAINT FK_Attachments_Topic FOREIGN KEY (TopicId) REFERENCES Topics(Id),
 CONSTRAINT CK_Attachment_Kind CHECK (Kind IN ('OriginalVoice','OriginalImage','Attachment')),
 CONSTRAINT CK_Attachment_Length CHECK (ByteLength >= 0)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
