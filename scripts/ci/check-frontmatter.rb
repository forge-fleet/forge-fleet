#!/usr/bin/env ruby
# frozen_string_literal: true
#
# Parse the YAML frontmatter of every agent and skill file.
#
# The editor and GitHub both read that block as YAML, and nothing else in the build looks at
# it: an unquoted `: ` inside a plain scalar makes the whole file render as a parse error, and
# the only symptom is a skill or agent that silently fails to load. This is the gate for that.
#
# Usage: scripts/ci/check-frontmatter.rb
#
# What this proves, and what it does not: a file's frontmatter parses and has the shape the
# harness reads. It does not prove the client discovers the file — discovery is a client
# property, verified in the client, and a green run here must not be reported as "the skill
# loads".

require 'yaml'

ROOT = File.expand_path('../..', __dir__)
AGENT_GLOB = File.join(ROOT, '.github/agents/*.agent.md')
SKILL_GLOB = File.join(ROOT, '.github/skills/*/SKILL.md')

# The tool aliases AGENTS.md pins for portability. A per-client name (`bash`, `view`) is
# rejected when the editor validates against the GitHub Copilot harness.
TOOL_ALIASES = %w[execute read edit search agent].freeze

# `---\n<block>\n---\n` at the very start of the file. CRLF is tolerated so a Windows checkout
# fails on content, not on line endings.
FRONTMATTER = /\A---\r?\n(.*?)\r?\n---(?:\r?\n|\z)/m

def check_file(path, kind)
  name = File.basename(path)
  text = File.read(path, encoding: 'UTF-8')

  match = FRONTMATTER.match(text)
  return ["#{name}: no YAML frontmatter block at the top of the file"] unless match

  begin
    data = YAML.safe_load(match[1])
  rescue Psych::SyntaxError => e
    # The message names a line inside the block; the block starts on line 2 of the file.
    return ["#{name}: frontmatter is not valid YAML — #{e.message}"]
  end

  return ["#{name}: frontmatter is not a mapping"] unless data.is_a?(Hash)

  errors = []

  %w[name description].each do |key|
    value = data[key]
    errors << "#{name}: `#{key}` is missing" if value.nil?
    errors << "#{name}: `#{key}` is empty" if value.is_a?(String) && value.strip.empty?
    errors << "#{name}: `#{key}` must be a string" if !value.nil? && !value.is_a?(String)
  end

  if kind == :agent
    tools = data['tools']
    if tools.nil?
      errors << "#{name}: `tools` is missing; an agent with no declaration is not portable"
    elsif !tools.is_a?(Array) || tools.empty?
      errors << "#{name}: `tools` must be a non-empty list of tool aliases"
    else
      unknown = tools - TOOL_ALIASES
      errors << "#{name}: unknown tool alias(es) #{unknown.join(', ')}; see AGENTS.md Portability" unless unknown.empty?
    end
  else
    # `.github/skills/<name>/SKILL.md` — the directory is how the client finds the skill, so a
    # `name:` that disagrees with it is a file the user cannot invoke.
    directory = File.basename(File.dirname(path))
    if data['name'].is_a?(String) && data['name'] != directory
      errors << "#{name}: `name` is #{data['name'].inspect} but the skill directory is #{directory.inspect}"
    end
  end

  errors
end

agents = Dir.glob(AGENT_GLOB).sort
skills = Dir.glob(SKILL_GLOB).sort

# An empty glob would make this check pass while checking nothing — the failure mode a gate
# must not have.
abort 'check-frontmatter: no agent files found; the glob no longer matches the layout' if agents.empty?
abort 'check-frontmatter: no skill files found; the glob no longer matches the layout' if skills.empty?

errors = agents.flat_map { |path| check_file(path, :agent) }
errors += skills.flat_map { |path| check_file(path, :skill) }

if errors.empty?
  puts "check-frontmatter: #{agents.length} agent file(s) and #{skills.length} skill file(s) parse"
  exit 0
end

warn 'check-frontmatter: frontmatter problems:'
errors.each { |error| warn "  - #{error}" }
exit 1
