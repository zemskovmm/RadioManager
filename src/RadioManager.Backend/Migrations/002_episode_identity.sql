CREATE TABLE IF NOT EXISTS EpisodeRevisions (
 EpisodeId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin PRIMARY KEY,
 Revision BIGINT NOT NULL DEFAULT 1,
 CONSTRAINT FK_EpisodeRevision_Episode FOREIGN KEY (EpisodeId) REFERENCES Episodes(Id)
) ENGINE=InnoDB;
INSERT IGNORE INTO EpisodeRevisions (EpisodeId) SELECT Id FROM Episodes;
CREATE TABLE IF NOT EXISTS CurrentEpisode (
 Singleton TINYINT PRIMARY KEY,
 Generation BIGINT NOT NULL DEFAULT 1,
 EpisodeId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
 CONSTRAINT CK_CurrentEpisode_Singleton CHECK (Singleton=1),
 CONSTRAINT FK_CurrentEpisode_Episode FOREIGN KEY (EpisodeId) REFERENCES Episodes(Id)
) ENGINE=InnoDB;
INSERT IGNORE INTO CurrentEpisode (Singleton) VALUES (1);
