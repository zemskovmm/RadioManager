CREATE TABLE IF NOT EXISTS PreparationRetrievalDiagnostics (
 TopicId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 AttemptId CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 Availability VARCHAR(48) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
 CandidatesBounded BOOLEAN NOT NULL,
 QueryTruncated BOOLEAN NOT NULL,
 RejectedPoints INT NOT NULL,
 PRIMARY KEY (TopicId,AttemptId),
 CONSTRAINT FK_PreparationRetrieval_Topic FOREIGN KEY (TopicId) REFERENCES Topics(Id)
) ENGINE=InnoDB;
