-- Customer JWT sign-in: one row for each signed-in device. Only the refresh token's SHA-256 hash is stored.
-- Safe to run more than once. Written for SQL Server 2016 RTM.
IF OBJECT_ID(N'dbo.CustomerRefreshToken', N'U') IS NULL
    CREATE TABLE dbo.CustomerRefreshToken
    (
        TokenID uniqueidentifier NOT NULL CONSTRAINT PK_CustomerRefreshToken PRIMARY KEY,
        CustomerID uniqueidentifier NOT NULL,
        TokenHash binary(32) NOT NULL CONSTRAINT UX_CustomerRefreshToken_Hash UNIQUE,
        CreatedUtc datetime2(0) NOT NULL,
        LastUsedUtc datetime2(0) NOT NULL,
        ExpiresUtc datetime2(0) NOT NULL
    );
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.CustomerRefreshToken')
               AND name = N'IX_CustomerRefreshToken_Customer')
    CREATE INDEX IX_CustomerRefreshToken_Customer ON dbo.CustomerRefreshToken (CustomerID);
GO
