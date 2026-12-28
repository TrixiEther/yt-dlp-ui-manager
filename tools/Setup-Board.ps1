#requires -Version 7.0
<#
  Without -Apply, only list open milestone issues via the public API.
  For -Apply use GitHub CLI with the project scope. Never pass a token as a parameter.
#>
[CmdletBinding()]
param([switch]$Apply)

$ErrorActionPreference = 'Stop'
$owner = 'TrixiEther'
$repo = 'yt-dlp-ui-manager'
$title = 'yt-dlp-ui-manager'
$api = "https://api.github.com/repos/$owner/$repo"
$milestone = Invoke-RestMethod "$api/milestones/1" -MaximumRedirection 0
if ($milestone.title -cne 'v0.10.0') { throw 'Unexpected milestone' }
$issues = Invoke-RestMethod "$api/issues?milestone=1&state=open&per_page=100&sort=created&direction=asc" -MaximumRedirection 0
if ($issues.Count -ge 100) { throw 'Review pagination before continuing' }
$issues = @($issues | Where-Object { !$_.pull_request })
if (!$issues.Count) { throw 'No open issues in milestone' }
$columns = @('Backlog', 'Запланировано', 'В работе', 'Проверка', 'Готово')
"$title · $($milestone.title) · $($issues.Count)"
$columns -join ' | '
$issues | ForEach-Object { "#$($_.number) $($_.title)" }
if (!$Apply) { 'Preview only. Use -Apply to create or update the linked board.'; return }

function Invoke-Graph([string]$Query, [hashtable]$Variables = @{}) {
    $payload = @{query=$Query; variables=$Variables} | ConvertTo-Json -Depth 10 -Compress
    $response = $payload | gh api graphql --hostname github.com --input -
    if ($LASTEXITCODE) { throw 'GitHub request failed. Check gh authentication and project scope.' }
    $result = $response | ConvertFrom-Json
    if ($result.errors) { throw ($result.errors.message -join ', ') }
    return $result.data
}

$info = Invoke-Graph 'query($owner:String!, $repo:String!) {
  viewer { login id }
  repository(owner:$owner, name:$repo) {
    id viewerPermission projectsV2(first:100) { nodes { id title closed } pageInfo { hasNextPage } }
  }
}' @{owner=$owner; repo=$repo}
if ($info.viewer.login -ine $owner -or $info.repository.viewerPermission -ne 'ADMIN') { throw 'Check GitHub account' }
$projects = $info.repository.projectsV2
if ($projects.pageInfo.hasNextPage) { throw 'Review all projects before creating another one' }
$matches = @($projects.nodes | Where-Object title -eq $title)
if ($matches.Count -gt 1 -or $matches[0].closed) { throw 'Ambiguous or closed project' }
$projectId = $matches[0].id
if (!$projectId) {
    $created = Invoke-Graph 'mutation($input:CreateProjectV2Input!) {
      createProjectV2(input:$input) { projectV2 { id } }
    }' @{input=@{ownerId=$info.viewer.id; repositoryId=$info.repository.id; title=$title}}
    $projectId = $created.createProjectV2.projectV2.id
}

function Get-Board {
    $result = Invoke-Graph 'query($id:ID!) {
      node(id:$id) { ... on ProjectV2 {
        url owner { ... on User { login } }
        field(name:"Status") { ... on ProjectV2SingleSelectField { id options { id name } } }
        views(first:100) { nodes { name layout number } }
        items(first:100) { pageInfo { hasNextPage } nodes {
          id content { ... on Issue { id } }
          fieldValueByName(name:"Status") { ... on ProjectV2ItemFieldSingleSelectValue { name } }
        } }
      } }
    }' @{id=$projectId}
    $board = $result.node
    if ($board.owner.login -ine $owner -or !$board.field.id -or $board.items.pageInfo.hasNextPage) {
        throw 'Review owner, status field or item pagination'
    }
    return $board
}

$board = Get-Board
if (($board.field.options.name -join '|') -cne ($columns -join '|')) {
    if ($board.items.nodes.Count -or ($board.field.options.name -join '|') -ine 'Todo|In Progress|Done') {
        throw 'Existing project has custom statuses or items. No columns were modified.'
    }
    $defaults = $board.field.options
    $options = @(
        @{name=$columns[0]; color='GRAY'; description='Идеи и новые обращения'}
        @{name=$columns[1]; color='BLUE'; description='Включено в план версии'; id=$defaults[0].id}
        @{name=$columns[2]; color='YELLOW'; description='Идёт разработка'; id=$defaults[1].id}
        @{name=$columns[3]; color='PURPLE'; description='Проверка изменений'}
        @{name=$columns[4]; color='GREEN'; description='Работа завершена'; id=$defaults[2].id}
    )
    $null = Invoke-Graph 'mutation($input:UpdateProjectV2FieldInput!) {
      updateProjectV2Field(input:$input) { clientMutationId }
    }' @{input=@{fieldId=$board.field.id; singleSelectOptions=$options}}
    $board = Get-Board
}
$planned = ($board.field.options | Where-Object name -eq $columns[1]).id
if (!$planned) { throw 'Missing planned status' }
if (!($board.views.nodes | Where-Object layout -eq 'BOARD_LAYOUT')) {
    $null = Invoke-Graph 'mutation($input:CreateProjectV2ViewInput!) {
      createProjectV2View(input:$input) { clientMutationId }
    }' @{input=@{projectId=$projectId; name='Доска'; layout='BOARD_LAYOUT'}}
}
foreach ($issue in $issues) {
    $card = $board.items.nodes | Where-Object { $_.content.id -eq $issue.node_id }
    if ($card.fieldValueByName.name) { continue }
    $itemId = $card.id
    if (!$itemId) {
        $added = Invoke-Graph 'mutation($input:AddProjectV2ItemByIdInput!) {
          addProjectV2ItemById(input:$input) { item { id } }
        }' @{input=@{projectId=$projectId; contentId=$issue.node_id}}
        $itemId = $added.addProjectV2ItemById.item.id
    }
    $null = Invoke-Graph 'mutation($input:UpdateProjectV2ItemFieldValueInput!) {
      updateProjectV2ItemFieldValue(input:$input) { clientMutationId }
    }' @{input=@{projectId=$projectId; itemId=$itemId; fieldId=$board.field.id; value=@{singleSelectOptionId=$planned}}}
}
$board = Get-Board
$view = $board.views.nodes | Where-Object layout -eq 'BOARD_LAYOUT' | Select-Object -First 1
$ready = @($board.items.nodes | Where-Object { $_.fieldValueByName.name } | ForEach-Object { $_.content.id })
if (!$view -or ($issues | Where-Object { $_.node_id -notin $ready })) { throw 'Incomplete board' }
"$($board.url)/views/$($view.number)"
