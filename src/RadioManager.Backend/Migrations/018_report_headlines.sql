CREATE TABLE IF NOT EXISTS ReportHeadlines (
 TopicId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
 TitleHash CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 IncludeTitle BOOLEAN NOT NULL,
 CONSTRAINT CK_ReportHeadlines_Include CHECK (IncludeTitle IN (0,1)),
 CONSTRAINT FK_ReportHeadlines_Topic FOREIGN KEY (TopicId) REFERENCES Topics(Id)
) ENGINE=InnoDB;
