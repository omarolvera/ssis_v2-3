SELECT c.CustomerId, o.OrderId
FROM Sales.dbo.Customer AS c
JOIN Sales.dbo.Orders AS o ON o.CustomerId = c.CustomerId;

INSERT INTO Audit.dbo.ProcessLog (Message)
SELECT 'Completed';
