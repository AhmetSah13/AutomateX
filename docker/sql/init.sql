-- Idempotent. Each service gets its own database and a login with access to that database only.
-- $(...) values come from environment variables read by sqlcmd.
:on error exit

IF DB_ID('AutomateX_Workflows') IS NULL CREATE DATABASE AutomateX_Workflows;
IF DB_ID('AutomateX_Executions') IS NULL CREATE DATABASE AutomateX_Executions;
GO

IF SUSER_ID('workflow_service') IS NULL CREATE LOGIN workflow_service WITH PASSWORD = '$(WORKFLOW_DB_PASSWORD)';
ELSE ALTER LOGIN workflow_service WITH PASSWORD = '$(WORKFLOW_DB_PASSWORD)';

IF SUSER_ID('execution_service') IS NULL CREATE LOGIN execution_service WITH PASSWORD = '$(EXECUTION_DB_PASSWORD)';
ELSE ALTER LOGIN execution_service WITH PASSWORD = '$(EXECUTION_DB_PASSWORD)';
GO

-- db_ddladmin is needed because the services apply their own migrations in local development.
USE AutomateX_Workflows;
IF USER_ID('workflow_service') IS NULL CREATE USER workflow_service FOR LOGIN workflow_service;
ALTER ROLE db_datareader ADD MEMBER workflow_service;
ALTER ROLE db_datawriter ADD MEMBER workflow_service;
ALTER ROLE db_ddladmin ADD MEMBER workflow_service;
GO

USE AutomateX_Executions;
IF USER_ID('execution_service') IS NULL CREATE USER execution_service FOR LOGIN execution_service;
ALTER ROLE db_datareader ADD MEMBER execution_service;
ALTER ROLE db_datawriter ADD MEMBER execution_service;
ALTER ROLE db_ddladmin ADD MEMBER execution_service;
GO
