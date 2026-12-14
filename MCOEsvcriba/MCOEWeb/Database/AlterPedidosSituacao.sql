-- Coluna para situação do pedido (API Tiny: situacao)
IF COL_LENGTH('dbo.PEDIDOS', 'Situacao') IS NULL
BEGIN
    ALTER TABLE dbo.PEDIDOS
        ADD Situacao VARCHAR(50) NULL;
END
GO
