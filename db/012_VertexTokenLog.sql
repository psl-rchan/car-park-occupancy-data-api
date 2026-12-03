-- 012_VertexTokenLog.sql
-- Additive table dbo.VertexTokenLog.
-- One row per Vertex/Gemini generateContent attempt (official-hourly,
-- ad-hoc /predict, failures, and per-park retries).
-- Stores CallTimeHk, catalog CarParkCode, CallPurpose, ModelName,
-- Succeeded, AttemptNumber, and usageMetadata token counts only.
-- Does not store prompt text, completion text, raw token ids/values,
-- API keys, or secrets.
-- CallTimeHk is Asia/Hong_Kong DATETIMEOFFSET with offset exactly +08:00.
-- CallPurpose is OfficialHourly or AdHocPredict only.
-- Does not alter dbo.CarPark, dbo.OccupancySnapshot, or
-- dbo.OfficialHourlyOccupancy.
-- Does not INSERT catalog rows or seed values.
-- Idempotent: safe to re-run.

IF OBJECT_ID(N'dbo.CarPark', N'U') IS NULL
BEGIN
    RAISERROR(N'dbo.CarPark does not exist; run db/004_CarPark.sql first.', 16, 1);
    RETURN;
END
GO

IF OBJECT_ID(N'dbo.VertexTokenLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.VertexTokenLog
    (
        Id                    BIGINT            NOT NULL IDENTITY(1, 1),
        CallTimeHk            DATETIMEOFFSET(7) NOT NULL,
        CarParkCode           NVARCHAR(20)      NOT NULL,
        CallPurpose           NVARCHAR(20)      NOT NULL,
        ModelName             NVARCHAR(200)     NOT NULL,
        Succeeded             BIT               NOT NULL,
        AttemptNumber         INT               NULL,
        PromptTokenCount      INT               NULL,
        CandidatesTokenCount  INT               NULL,
        TotalTokenCount       INT               NULL,
        CONSTRAINT PK_VertexTokenLog
            PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT FK_VertexTokenLog_CarPark
            FOREIGN KEY (CarParkCode) REFERENCES dbo.CarPark (CarParkCode),
        CONSTRAINT CK_VertexTokenLog_CallTimeHk_Offset
            CHECK (DATEPART(TZOFFSET, CallTimeHk) = 480),
        CONSTRAINT CK_VertexTokenLog_CallPurpose
            CHECK (CallPurpose IN (N'OfficialHourly', N'AdHocPredict')),
        CONSTRAINT CK_VertexTokenLog_AttemptNumber
            CHECK (AttemptNumber IS NULL OR AttemptNumber >= 1),
        CONSTRAINT CK_VertexTokenLog_PromptTokenCount
            CHECK (PromptTokenCount IS NULL OR PromptTokenCount >= 0),
        CONSTRAINT CK_VertexTokenLog_CandidatesTokenCount
            CHECK (CandidatesTokenCount IS NULL OR CandidatesTokenCount >= 0),
        CONSTRAINT CK_VertexTokenLog_TotalTokenCount
            CHECK (TotalTokenCount IS NULL OR TotalTokenCount >= 0)
    );

    CREATE NONCLUSTERED INDEX IX_VertexTokenLog_CallTimeHk
        ON dbo.VertexTokenLog (CallTimeHk DESC, CallPurpose, CarParkCode);
END
GO
