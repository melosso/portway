SET NOCOUNT ON;
GO
CREATE OR ALTER FUNCTION dbo.Pick(@Row INT, @Salt INT, @Size INT) RETURNS INT WITH SCHEMABINDING AS
BEGIN
    RETURN ABS(CAST(CAST(SUBSTRING(HASHBYTES('MD5', CONCAT(@Row, ':', @Salt)), 1, 4) AS INT) AS BIGINT)) % @Size;
END;
GO
IF OBJECT_ID('dbo.ItemAssortment') IS NULL
CREATE TABLE dbo.ItemAssortment (
    ID INT PRIMARY KEY,
    Assortment INT NOT NULL UNIQUE,
    Code NVARCHAR(20) NOT NULL,
    Description NVARCHAR(100) NOT NULL,
    sysguid UNIQUEIDENTIFIER NOT NULL
);
IF OBJECT_ID('dbo.Items') IS NULL
CREATE TABLE dbo.Items (
    ItemCode NVARCHAR(30) PRIMARY KEY,
    Description NVARCHAR(100) NOT NULL,
    Assortment INT NULL,
    sysguid UNIQUEIDENTIFIER NOT NULL
);
IF OBJECT_ID('Portway.ProductStock') IS NULL
CREATE TABLE Portway.ProductStock (
    ItemCode NVARCHAR(30) PRIMARY KEY,
    Warehouse NVARCHAR(10) NOT NULL,
    WarehouseLocation NVARCHAR(20) NULL,
    QuantityInStock DECIMAL(18, 3) NOT NULL,
    QuantityInFreeStock DECIMAL(18, 3) NOT NULL,
    QuantityInOrder DECIMAL(18, 3) NOT NULL
);
IF OBJECT_ID('dbo.StockLevels') IS NULL
CREATE TABLE dbo.StockLevels (
    Sku NVARCHAR(30) PRIMARY KEY,
    Warehouse NVARCHAR(10) NOT NULL,
    Quantity INT NOT NULL,
    UpdatedAt DATETIME2(0) NOT NULL
);
IF OBJECT_ID('dbo.OutstandingItems') IS NULL
CREATE TABLE dbo.OutstandingItems (
    ID INT PRIMARY KEY,
    DebtorNumber NVARCHAR(20) NOT NULL,
    InvoiceNumber NVARCHAR(20) NOT NULL,
    InvoiceDate DATE NOT NULL,
    DueDate DATE NOT NULL,
    Amount DECIMAL(18, 2) NOT NULL,
    OutstandingAmount DECIMAL(18, 2) NOT NULL,
    CurrencyCode NCHAR(3) NOT NULL,
    Description NVARCHAR(200) NULL
);
IF OBJECT_ID('dbo.WebhookData') IS NULL
BEGIN
    CREATE TABLE dbo.WebhookData (
        Id INT IDENTITY(1, 1) PRIMARY KEY,
        WebhookId NVARCHAR(100) NOT NULL,
        Payload NVARCHAR(MAX) NOT NULL,
        ReceivedAt DATETIME2 NOT NULL,
        DeliveryId NVARCHAR(255) NULL,
        ProcessedAt DATETIME2 NULL
    );
    CREATE UNIQUE INDEX UX_WebhookData_Delivery ON dbo.WebhookData (WebhookId, DeliveryId) WHERE DeliveryId IS NOT NULL;
END;
GO
IF NOT EXISTS (SELECT 1 FROM dbo.ItemAssortment)
INSERT INTO dbo.ItemAssortment (ID, Assortment, Code, Description, sysguid)
SELECT value, value * 10, CONCAT('AS', FORMAT(value, '000')),
       CONCAT(CHOOSE(dbo.Pick(value, 1, 5) + 1, N'Pallets', N'Racking', N'Packaging', N'Tools', N'Büro & Papier'), ' ', value),
       CAST(HASHBYTES('MD5', CONCAT('assortment', value)) AS UNIQUEIDENTIFIER)
FROM GENERATE_SERIES(1, 60);

IF NOT EXISTS (SELECT 1 FROM dbo.Items)
INSERT INTO dbo.Items (ItemCode, Description, Assortment, sysguid)
SELECT CONCAT('ITEM-', FORMAT(value, '00000')),
       CONCAT(CHOOSE(dbo.Pick(value, 2, 6) + 1, N'Shelf board', N'Euro pallet', N'Stretch film', N'Hand truck', N'Label ''A6''', N'Stück Karton'), ' ', value),
       IIF(value % 50 = 0, NULL, (dbo.Pick(value, 3, 60) + 1) * 10),
       CAST(HASHBYTES('MD5', CONCAT('item', value)) AS UNIQUEIDENTIFIER)
FROM GENERATE_SERIES(1, 10000);

IF NOT EXISTS (SELECT 1 FROM Portway.ProductStock)
INSERT INTO Portway.ProductStock (ItemCode, Warehouse, WarehouseLocation, QuantityInStock, QuantityInFreeStock, QuantityInOrder)
SELECT CONCAT('ITEM-', FORMAT(value, '00000')), CONCAT('WH', dbo.Pick(value, 4, 8) + 1),
       IIF(value % 20 = 0, NULL, CONCAT(CHAR(65 + dbo.Pick(value, 5, 6)), '-', FORMAT(dbo.Pick(value, 6, 40), '00'))),
       dbo.Pick(value, 7, 5000), dbo.Pick(value, 7, 5000) * 0.8, dbo.Pick(value, 8, 700)
FROM GENERATE_SERIES(1, 10000);

IF NOT EXISTS (SELECT 1 FROM dbo.StockLevels)
INSERT INTO dbo.StockLevels (Sku, Warehouse, Quantity, UpdatedAt)
SELECT CONCAT('ITEM-', FORMAT(value, '00000')), CONCAT('WH', dbo.Pick(value, 4, 8) + 1), dbo.Pick(value, 7, 5000),
       DATEADD(MINUTE, dbo.Pick(value, 9, 500000), '2025-01-01')
FROM GENERATE_SERIES(1, 10000);

IF NOT EXISTS (SELECT 1 FROM dbo.OutstandingItems)
INSERT INTO dbo.OutstandingItems (ID, DebtorNumber, InvoiceNumber, InvoiceDate, DueDate, Amount, OutstandingAmount, CurrencyCode, Description)
SELECT value, CONCAT('', 60000 + dbo.Pick(value, 10, 5000)), CONCAT('INV-', FORMAT(value, '000000')),
       DATEADD(DAY, dbo.Pick(value, 11, 700), '2024-01-01'), DATEADD(DAY, dbo.Pick(value, 11, 700) + 30, '2024-01-01'),
       dbo.Pick(value, 12, 1000000) / 100.0, dbo.Pick(value, 12, 1000000) / IIF(value % 4 = 0, 200.0, 100.0),
       CHOOSE(dbo.Pick(value, 13, 3) + 1, 'EUR', 'USD', 'GBP'), IIF(value % 9 = 0, NULL, CONCAT('Invoice ', value))
FROM GENERATE_SERIES(1, 8000);

IF NOT EXISTS (SELECT 1 FROM Portway.CompanyDivisions WHERE DivisionId >= 1000)
INSERT INTO Portway.CompanyDivisions (DivisionId, DivisionName, ParentDivisionId, DivisionHeadId, DivisionHeadName, DepartmentCount, EmployeeCount, Location, Region, Budget, StrategicFocus, IsActive, LastReviewDate, OwnerId)
SELECT 1000 + value, CONCAT('Division ', value), (dbo.Pick(value, 14, 5) + 1) * 10, 2000 + value, CONCAT('Head ', value),
       dbo.Pick(value, 15, 9) + 1, dbo.Pick(value, 16, 400), CHOOSE(dbo.Pick(value, 17, 4) + 1, N'Amsterdam', N'Köln', N'Lyon', N'Łódź'), 'Europe',
       dbo.Pick(value, 18, 5000000), IIF(value % 6 = 0, NULL, 'Regional growth'), IIF(value % 10 = 0, 0, 1), DATEADD(DAY, dbo.Pick(value, 19, 700), '2024-01-01'), 501
FROM GENERATE_SERIES(1, 2000);

IF NOT EXISTS (SELECT 1 FROM Portway.CompanyEmployees WHERE EmployeeId >= 2000)
INSERT INTO Portway.CompanyEmployees (EmployeeId, FirstName, LastName, Email, Phone, JobTitle, DepartmentId, DepartmentName, DivisionId, DivisionName, ManagerId, ManagerName, HireDate, TerminationDate, EmploymentStatus, EmployeeType, Location, BirthDate, IsActive, LastReviewDate, SalaryGrade, OwnerId)
SELECT 2000 + value, CHOOSE(dbo.Pick(value, 20, 6) + 1, N'Anna', N'Björn', N'Chloé', N'Daan', N'Jürgen', N'Inês'),
       CHOOSE(dbo.Pick(value, 21, 6) + 1, N'Jansen', N'O''Brien', N'Müller', N'García', N'de Vries', N'Kowalski'),
       CONCAT('employee', value, '@company.com'), CONCAT('555-', FORMAT(value, '0000')),
       CHOOSE(dbo.Pick(value, 22, 4) + 1, 'Engineer', 'Buyer', 'Controller', 'Planner'), 201, 'Engineering', 10, 'Technology', 1005, 'James Carter',
       DATEADD(DAY, dbo.Pick(value, 23, 4000), '2012-01-01'), IIF(value % 12 = 0, '2025-06-30', NULL), IIF(value % 12 = 0, 'Terminated', 'Active'),
       IIF(value % 5 = 0, 'Part-Time', 'Full-Time'), 'New York HQ', DATEADD(DAY, dbo.Pick(value, 24, 12000), '1965-01-01'), IIF(value % 12 = 0, 0, 1),
       DATEADD(DAY, dbo.Pick(value, 25, 700), '2024-01-01'), CONCAT('S', dbo.Pick(value, 26, 5) + 1), 501
FROM GENERATE_SERIES(1, 5000);

IF NOT EXISTS (SELECT 1 FROM dbo.ServiceRequestCategories)
INSERT INTO dbo.ServiceRequestCategories (CategoryId, CategoryName, Description)
VALUES (1, 'Network', 'Connectivity'), (2, 'Hardware', 'Devices'), (3, 'Software', 'Applications'), (4, 'Access', 'Accounts and permissions'), (5, 'Other', NULL);

IF NOT EXISTS (SELECT 1 FROM dbo.ServiceRequests)
BEGIN
    INSERT INTO dbo.ServiceRequests (RequestId, CustomerCode, Title, Description, Priority, Status, CategoryId, AssignedTo, CreatedBy, CreatedDate, LastModifiedBy, LastModifiedDate, ResolvedDate, DueDate, IsDeleted)
    SELECT CAST(HASHBYTES('MD5', CONCAT('request', value)) AS UNIQUEIDENTIFIER), CONCAT('CUST', FORMAT(dbo.Pick(value, 27, 900) + 1, '000')),
           CONCAT('Service request ', value), CONCAT(N'Störung gemeldet by "customer" ', value, CHAR(10), 'Second line'), dbo.Pick(value, 28, 5) + 1,
           CHOOSE(dbo.Pick(value, 29, 5) + 1, 'New', 'Open', 'Resolved', 'Closed', 'Cancelled'), dbo.Pick(value, 30, 5) + 1,
           IIF(value % 7 = 0, NULL, CONCAT('agent', dbo.Pick(value, 31, 40))), 'seed', DATEADD(MINUTE, dbo.Pick(value, 32, 900000), '2024-01-01'), 'seed',
           DATEADD(MINUTE, dbo.Pick(value, 32, 900000) + 600, '2024-01-01'), IIF(dbo.Pick(value, 29, 5) = 2, DATEADD(MINUTE, dbo.Pick(value, 32, 900000) + 600, '2024-01-01'), NULL),
           DATEADD(MINUTE, dbo.Pick(value, 32, 900000) + 9000, '2024-01-01'), IIF(dbo.Pick(value, 29, 5) = 4, 1, 0)
    FROM GENERATE_SERIES(1, 10000);

    INSERT INTO dbo.ServiceRequestComments (RequestId, Comment, IsInternal, CreatedBy, CreatedDate)
    SELECT RequestId, CONCAT('Comment on ', Title), 0, 'seed', LastModifiedDate FROM dbo.ServiceRequests;
END;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ServiceRequestComments_RequestId')
CREATE INDEX IX_ServiceRequestComments_RequestId ON dbo.ServiceRequestComments (RequestId, CreatedDate DESC) INCLUDE (Comment);
GO
