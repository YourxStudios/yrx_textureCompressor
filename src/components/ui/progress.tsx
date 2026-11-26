import { cn } from "../../lib/utils";

type ProgressProps = {
  value: number;
  className?: string;
};

function Progress({ value, className }: ProgressProps) {
  const progress = Math.max(0, Math.min(100, value));
  return (
    <div
      className={cn("progress-track", className)}
      role="progressbar"
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={Math.round(progress)}
    >
      <div className="progress-fill" style={{ width: `${progress}%` }} />
    </div>
  );
}

export { Progress };
