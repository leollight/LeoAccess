import { AnimatePresence, motion } from 'framer-motion';

export function Preloader({ visible }: { visible: boolean }) {
  return (
    <AnimatePresence>
      {visible ? (
        <motion.div
          className="preloader"
          initial={{ opacity: 1 }}
          exit={{ opacity: 0 }}
          transition={{ duration: 0.55, ease: [0.22, 1, 0.36, 1] }}
          aria-hidden="true"
        >
          <div className="preloader-grid" />
          <div className="preloader-mark">
            <img
              className="preloader-logo"
              src="/brand/leo-access-logo.png"
              width="1536"
              height="1024"
              alt="LEO ACCESS"
            />
          </div>
          <div className="preloader-meta">
            <span>INITIALISING BRAND SYSTEM</span>
            <span>LEO ACCESS / 2026</span>
          </div>
          <div className="preloader-bar"><span /></div>
        </motion.div>
      ) : null}
    </AnimatePresence>
  );
}
