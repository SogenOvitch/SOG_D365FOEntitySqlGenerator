namespace D365EntitySqlGenerator.Services;

/// <summary>
/// How metadata names are written in SQL. The database synchronization adds a trailing underscore to a field named
/// after a keyword (Plan → PLAN_, Comment → COMMENT_). The two lists below reproduce it exactly on the 274,880 table
/// and entity fields of a development box.
/// </summary>
public static class SqlNames
{
    /// <summary>T-SQL reserved keywords: not usable as a bare identifier.</summary>
    private static readonly HashSet<string> TSqlReserved = Words(
        "ADD ALL ALTER AND ANY AS ASC AUTHORIZATION BACKUP BEGIN BETWEEN BREAK BROWSE BULK BY CASCADE CASE CHECK " +
        "CHECKPOINT CLOSE CLUSTERED COALESCE COLLATE COLUMN COMMIT COMPUTE CONSTRAINT CONTAINS CONTAINSTABLE CONTINUE " +
        "CONVERT CREATE CROSS CURRENT CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER CURSOR DATABASE DBCC " +
        "DEALLOCATE DECLARE DEFAULT DELETE DENY DESC DISK DISTINCT DISTRIBUTED DOUBLE DROP DUMP ELSE END ERRLVL ESCAPE " +
        "EXCEPT EXEC EXECUTE EXISTS EXIT EXTERNAL FETCH FILE FILLFACTOR FOR FOREIGN FREETEXT FREETEXTTABLE FROM FULL " +
        "FUNCTION GOTO GRANT GROUP HAVING HOLDLOCK IDENTITY IDENTITY_INSERT IDENTITYCOL IF IN INDEX INNER INSERT " +
        "INTERSECT INTO IS JOIN KEY KILL LEFT LIKE LINENO LOAD MERGE NATIONAL NOCHECK NONCLUSTERED NOT NULL NULLIF OF " +
        "OFF OFFSETS ON OPEN OPENDATASOURCE OPENQUERY OPENROWSET OPENXML OPTION OR ORDER OUTER OVER PERCENT PIVOT PLAN " +
        "PRECISION PRIMARY PRINT PROC PROCEDURE PUBLIC RAISERROR READ READTEXT RECONFIGURE REFERENCES REPLICATION " +
        "RESTORE RESTRICT RETURN REVERT REVOKE RIGHT ROLLBACK ROWCOUNT ROWGUIDCOL RULE SAVE SCHEMA SECURITYAUDIT SELECT " +
        "SEMANTICKEYPHRASETABLE SEMANTICSIMILARITYDETAILSTABLE SEMANTICSIMILARITYTABLE SESSION_USER SET SETUSER " +
        "SHUTDOWN SOME STATISTICS SYSTEM_USER TABLE TABLESAMPLE TEXTSIZE THEN TO TOP TRAN TRANSACTION TRIGGER TRUNCATE " +
        "TRY_CONVERT TSEQUAL UNION UNIQUE UNPIVOT UPDATE UPDATETEXT USE USER VALUES VARYING VIEW WAITFOR WHEN WHERE " +
        "WHILE WITH WITHIN WRITETEXT");

    /// <summary>Other words the synchronization also suffixes, although T-SQL accepts them as identifiers.</summary>
    private static readonly HashSet<string> AlsoSuffixed = Words(
        "ACCESS COMMENT CONFIRM CONNECT DECIMAL DUMMY INITIAL INTEGER LEVEL MAX MIN MODE MODIFY NUMBER ONCE PRIOR RAW " +
        "RESOURCE ROW ROWS SESSION SIZE START VALIDATE");

    /// <summary>The SQL column of a field: its name, with a trailing underscore when it is a keyword.</summary>
    public static string Column(string field) =>
        TSqlReserved.Contains(field) || AlsoSuffixed.Contains(field) ? field + "_" : field;

    /// <summary>An output column alias: bracketed when T-SQL reserves it, so the column keeps the entity field name.</summary>
    public static string OutputAlias(string name) => TSqlReserved.Contains(name) ? $"[{name}]" : name;

    private static HashSet<string> Words(string words) =>
        new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
}
