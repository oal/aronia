import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import { jobs, systemHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { JobPage, JobsPage, RunBadge, RunDialog, type Job } from "./Jobs.js";

function Page() {
  return (
    <StoryRouter path="/system/jobs">
      <JobsPage resume={null} />
    </StoryRouter>
  );
}

/**
 * Jobs: each job's schedule and last run, and Run now. A job's input is JSON checked by the core's dry run; a job that
 * removes data says so first, and from a session the core asks for a step-up before it runs.
 */
const meta = {
  title: "System/Jobs",
  component: Page,
  parameters: { fakeHost: systemHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The built-in jobs and the site's report job, which takes input. */
export const Default: Story = {};

/** A restored database: jobs that reach other systems wait until it is adopted. */
export const Restored: Story = { parameters: { fakeHost: systemHost({ restored: true }) } };

/** On a phone. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

function Run({ job }: { job: Job }) {
  return (
    <StoryRouter path="/system/jobs">
      <RunDialog job={job} onClose={() => undefined} onQueued={() => undefined} />
    </StoryRouter>
  );
}

/** Run now… for a job with input: the editor, and the schema it is checked against. */
export const RunWithInput: StoryObj<typeof Run> = { render: () => <Run job={{ ...jobs.report, lastRun: null } as unknown as Job} /> };

/** The input refused by the core: its pointer and words under the editor. */
export const RunWithBadInput: StoryObj<typeof Run> = {
  render: () => <Run job={{ ...jobs.report, lastRun: null } as unknown as Job} />,
  play: async () => {
    const page = within(document.body);
    const input = await page.findByRole("textbox", { name: /Input|Inndata/ });
    await userEvent.clear(input);
    await userEvent.click(input);
    await userEvent.paste('{"count": 2}');
    await expect(await page.findByText(/\/title/, { selector: ".field-error" }, { timeout: 3000 })).toBeTruthy();
  },
};

/** Run now… for a job that removes data: what that means, and the step-up it may ask for. */
export const RunDestructive: StoryObj<typeof Run> = { render: () => <Run job={{ ...jobs.prune, lastRun: null } as unknown as Job} /> };

function One({ name }: { name: string }) {
  return (
    <StoryRouter path={`/system/jobs/${name}`}>
      <JobPage name={name} />
    </StoryRouter>
  );
}

/** A job's page: its runs, with input, result and error, followed while one runs. */
export const JobRuns: StoryObj<typeof One> = { render: () => <One name="demo.report" /> };

/** A run's state. */
export const States: StoryObj<typeof RunBadge> = {
  render: () => (
    <p>
      <RunBadge state="queued" /> <RunBadge state="running" /> <RunBadge state="succeeded" /> <RunBadge state="failed" />
    </p>
  ),
};
