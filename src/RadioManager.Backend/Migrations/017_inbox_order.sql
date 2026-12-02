CREATE TABLE IF NOT EXISTS InboxPositions (
 TopicId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin PRIMARY KEY,
 Position BIGINT NOT NULL,
 CONSTRAINT FK_InboxPositions_Location FOREIGN KEY (TopicId) REFERENCES TopicLocations(TopicId) ON DELETE CASCADE,
 CONSTRAINT CK_InboxPositions_Position CHECK (Position >= 0),
 UNIQUE KEY UX_InboxPositions_Position (Position)
) ENGINE=InnoDB;